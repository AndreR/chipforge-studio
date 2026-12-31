using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class Stage3QualityOverhaulTests
{
    private static SidFontTier BuildTier(
        string kind,
        byte sustainWave,
        ushort ptInit = 0x0800,
        byte[]? attackChiffWaves = null,
        bool filtEnabled = false,
        byte filtMode = Gt2Constants.FilterLp,
        byte filtCutoff = 0x30,
        byte filtRes = 4,
        float loss = 0.35f,
        Dictionary<string, float>? crossEvalMatrix = null)
    {
        var wtRows = new List<SidFontWtRow>();
        if (attackChiffWaves is { Length: > 0 })
        {
            foreach (byte w in attackChiffWaves)
                wtRows.Add(new SidFontWtRow(w, 0x00));
        }
        wtRows.Add(new SidFontWtRow(sustainWave, 0x00));

        var genome = new SidFontGenomeData
        {
            Ad = 0x08,
            Sr = 0xA8,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            GateTimer = Gt2Constants.DefaultGateTimer,
            PtInit = ptInit,
            WtLoop = (sbyte)(wtRows.Count - 1),
            WtRows = wtRows,
        };

        SidFontFilterData? filter = filtEnabled
            ? new SidFontFilterData
            {
                Enabled = 1,
                Mode = filtMode,
                Cutoff = filtCutoff,
                Res = filtRes,
                VoiceMask = 0x07,
            }
            : null;

        return new SidFontTier
        {
            Kind = kind,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = filtEnabled,
            Loss = loss,
            CrossEvalMatrix = crossEvalMatrix,
            Layers =
            [
                new SidFontLayer
                {
                    Chip = "8580",
                    Genome = genome,
                    Filter = filter,
                },
            ],
        };
    }

    private static (TrackerRow[][] ChRows, QuantizedEvent?[][] ChActiveEv) AllocateTrackerBuffers(int numChannels, int totalRows)
    {
        var chRows = new TrackerRow[numChannels][];
        var chActiveEv = new QuantizedEvent?[numChannels][];
        for (int c = 0; c < numChannels; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        return (chRows, chActiveEv);
    }

    private static int AppendStaticFilterProg(SongTables tables, byte mode, byte res, byte cutoff, byte mask = 0x07)
    {
        int fp = tables.FtL.Count + 1;
        tables.FtL.Add(mode);
        tables.FtR.Add((byte)(((res & 0x0F) << 4) | (mask & 0x07)));
        tables.FtL.Add(0x00);
        tables.FtR.Add(cutoff);
        tables.AppendFtJump(0);
        return fp;
    }

    [Fact]
    public void FilterMaskPrimitives_IsExplicitlyDryInstrument_ProtectsSectionLiftedFilteredInstrument()
    {
        var origInstFp = new Dictionary<int, int>
        {
            [1] = 3,
            [2] = 0,
        };

        var sectionLiftedFiltered = new InstrumentDef
        {
            Id = 1,
            Name = "SectionLiftedFiltered",
            FtPtr = 0,
            IsPerNoteFilter = false,
            IsExplicitlyDryLayer = true,
        };
        var trulyDry = new InstrumentDef
        {
            Id = 2,
            Name = "TrulyDry",
            FtPtr = 0,
            IsPerNoteFilter = false,
            IsExplicitlyDryLayer = true,
        };

        Assert.False(FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(1, sectionLiftedFiltered, origInstFp));
        Assert.True(FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(2, trulyDry, origInstFp));
    }

    [Fact]
    public void FilterMaskPrimitives_ComputeUnionFilterMask_HonorsExclusiveOwnerUnionAndExcludesDry()
    {
        byte exclusiveMask = FilterMaskAndCoherencePrimitives.ComputeUnionFilterMask(
            [true, false, false],
            [false, true, true]);
        Assert.Equal((byte)0x01, exclusiveMask);

        byte unionMask = FilterMaskAndCoherencePrimitives.ComputeUnionFilterMask(
            [true, true, false],
            [false, false, true]);
        Assert.Equal((byte)0x03, unionMask);

        byte allDryMask = FilterMaskAndCoherencePrimitives.ComputeUnionFilterMask(
            [false, false, false],
            [true, true, true]);
        Assert.Equal((byte)0x00, allDryMask);

        // Explicitly dry bit MUST exclude the channel even when both wantsFilter and explicitlyDry are set.
        byte dryPrecedenceMask = FilterMaskAndCoherencePrimitives.ComputeUnionFilterMask(
            [true, true, false],
            [false, true, false]);
        Assert.Equal((byte)0x01, dryPrecedenceMask);
    }

    [Fact]
    public void FilterMaskPrimitives_ComputePatchSeamDistance_PreservesChiffAndDutySymmetryWhilePenalizingJumps()
    {
        var pulseBase = BuildTier(SidFontTierKinds.Dry1v, sustainWave: 0x41, ptInit: 0x0400);
        var pulseSymmetricDuty = BuildTier(SidFontTierKinds.Dry1v, sustainWave: 0x41, ptInit: 0x0C00);
        var pulseWithAttackChiff = BuildTier(
            SidFontTierKinds.Dry1v,
            sustainWave: 0x41,
            ptInit: 0x0400,
            attackChiffWaves: [0x81]);
        var sawDry = BuildTier(SidFontTierKinds.Dry1v, sustainWave: 0x21, filtEnabled: false);
        var pulseLpCutoff20 = BuildTier(
            SidFontTierKinds.Filtered1v,
            sustainWave: 0x41,
            ptInit: 0x0800,
            filtEnabled: true,
            filtMode: Gt2Constants.FilterLp,
            filtCutoff: 20,
            filtRes: 4);

        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(pulseBase, pulseBase), 10);
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(pulseBase, pulseSymmetricDuty), 10);
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(pulseWithAttackChiff, pulseBase), 10);

        double largeJump = FilterMaskAndCoherencePrimitives.ComputePatchSeamDistance(sawDry, pulseLpCutoff20);
        Assert.True(largeJump > 1.4, $"Expected large seam distance > 1.4 between Saw+Dry and Pulse+LP+Cutoff20, got {largeJump:F4}.");
    }

    [Fact]
    public void FilterMaskPrimitives_CloneMaskedFilterProgram_RemapsInternalSymbolicJumpAndCaches()
    {
        var tables = new SongTables();
        int baseFp = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp);
        tables.FtR.Add(0x47); // Res=4, Mask=0x07
        tables.FtL.Add(0x00);
        tables.FtR.Add(0x28);
        tables.AppendFtJump(baseFp);

        var cache = new Dictionary<(int BaseFp, byte Mask), int>();
        int newFp = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
            tables, baseFp, targetMask: 0x01, cache, maxTableRows: Gt2Constants.MaxTableRows);

        Assert.NotEqual(baseFp, newFp);
        Assert.Equal(6, tables.FtL.Count);
        Assert.Equal(0x01, tables.FtR[newFp - 1] & 0x07);
        Assert.Equal(newFp, tables.GetFtJumpTarget(newFp + 2));

        int countAfterFirstClone = tables.FtL.Count;
        int cachedFp = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
            tables, baseFp, targetMask: 0x01, cache, maxTableRows: Gt2Constants.MaxTableRows);
        Assert.Equal(newFp, cachedFp);
        Assert.Equal(countAfterFirstClone, tables.FtL.Count);

        // With maxTableRows below origCount + neededRows (6 + 3 = 9), cloning must abort cleanly.
        int blockedFp = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
            tables, baseFp, targetMask: 0x02, cache, maxTableRows: countAfterFirstClone + 1);
        Assert.Equal(baseFp, blockedFp);
        Assert.Equal(countAfterFirstClone, tables.FtL.Count);
    }

    [Fact]
    public void AreFilterHardwarePropsCompatible_UsesPhysicalCutoffOctaveBound()
    {
        const byte lp = Gt2Constants.FilterLp;
        const byte bp = Gt2Constants.FilterBp;

        // MOS 8580 exact reSID-fp Hz (5.5 * fc11 + 20):
        // 0x05 (196 Hz) vs 0x10 (584 Hz) = 1.57 oct -> incompatible (even though byte delta 11 <= 12).
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x05, 4, false, lp, 0x10, 4, false, is6581: false));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x10, 4, false, lp, 0x05, 4, false, is6581: false)); // symmetry

        // 0x0A (460 Hz) vs 0x0D (592 Hz) = 0.364 oct > 0.35 -> incompatible (matches Audio Judge FilterLeakOrJump).
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x0A, 4, false, lp, 0x0D, 4, false, is6581: false));

        // 0x0A (460 Hz) vs 0x0C (548 Hz) = 0.253 oct <= 0.35 -> compatible.
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x0A, 4, false, lp, 0x0C, 4, false, is6581: false));

        // High-cutoff 0xB9 (8160 Hz) vs 0xC9 (8864 Hz) = 0.119 oct -> compatible (even though byte delta 16 > 12).
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0xB9, 4, false, lp, 0xC9, 4, false, is6581: false));
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0xC9, 4, false, lp, 0xB9, 4, false, is6581: false)); // symmetry

        // MOS 6581 exact reSID-fp Type-3 FET Hz (matches native detectors.rs tests):
        // Flat low end: 0x00 (~220 Hz) vs 0x01 (~221 Hz) and 0x05 vs 0x10 -> compatible.
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x00, 4, false, lp, 0x01, 4, false, is6581: true));
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x05, 4, false, lp, 0x10, 4, false, is6581: true));

        // Steep mid region: 0x60 (~510 Hz) vs 0x70 (~826 Hz) = ~0.70 oct -> incompatible.
        double f60 = FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(0x60, is6581: true);
        double f70 = FilterMaskAndCoherencePrimitives.CutoffByteToHzExact(0x70, is6581: true);
        double oct60_70 = Math.Log2(f70 / f60);
        Assert.InRange(oct60_70, 0.65, 0.75);
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x60, 4, false, lp, 0x70, 4, false, is6581: true));

        // Edge cases: identical zero, clamping >255, negative cutoff, sweep, mode mismatch, res delta, <=0 / NaN bounds.
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0, 4, false, lp, 0, 4, false));
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 255, 4, false, lp, 300, 4, false));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, -1, 4, false, lp, 0, 4, false));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x50, 4, true, lp, 0x50, 4, false));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x50, 4, false, bp, 0x50, 4, false));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x50, 4, false, lp, 0x50, 8, false)); // res delta 4 > 3
        Assert.True(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x50, 4, false, lp, 0x50, 4, false, maxCutoffOctaves: 0.0));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x50, 4, false, lp, 0x51, 4, false, maxCutoffOctaves: 0.0));
        Assert.False(FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            lp, 0x50, 4, false, lp, 0x50, 4, false, maxCutoffOctaves: double.NaN));
    }

    [Fact]
    public void PhraseViterbi_AlleMeineEntchen_SuppressesTimbreJumpForBriefPassingHighNotes()
    {
        const string midKey = "mid/short/mid/retrigger";
        const string highKey = "high/short/mid/retrigger";

        var midTier = BuildTier(
            SidFontTierKinds.Filtered1v,
            sustainWave: 0x41,
            filtEnabled: true,
            filtMode: Gt2Constants.FilterLp,
            filtCutoff: 32,
            loss: 0.25f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [highKey] = 0.55f,
            });
        var highTier = BuildTier(
            SidFontTierKinds.Dry1v,
            sustainWave: 0x21,
            filtEnabled: false,
            loss: 0.35f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [midKey] = 1.80f,
            });

        var midCell = new SidFontCell { Register = "mid", Duration = "short", Tiers = [midTier] };
        var highCell = new SidFontCell { Register = "high", Duration = "short", Tiers = [highTier] };
        var entry = new SidFontEntry
        {
            Id = "gm:073",
            Name = "Flute",
            GmProgram = 73,
            Cells = [midCell, highCell],
        };

        var phrases = new List<PhraseCellObservation>
        {
            new([(midKey, midCell, midTier, 32.0)], PrecededByRest: false, TotalWeight: 32.0, ObservationDurationsSec: null),
            new([(highKey, highCell, highTier, 4.0)], PrecededByRest: false, TotalWeight: 4.0, ObservationDurationsSec: null),
            new([(midKey, midCell, midTier, 32.0)], PrecededByRest: false, TotalWeight: 32.0, ObservationDurationsSec: null),
        };

        var resolved = SidFontAutotuneHook.SolveTrackPhraseViterbi(entry, phrases, lambdaBudget: 0.18, phraseHeadrooms: null);

        Assert.Equal(3, resolved.Count);
        Assert.Equal(midKey, resolved[0].CellKey);
        Assert.Equal(midKey, resolved[1].CellKey);
        Assert.Equal(midKey, resolved[2].CellKey);
    }

    [Fact]
    public void PhraseViterbi_TwoPartPiano_AllowsRegisterSwitchAcrossRestWhenStayLossDominates()
    {
        const string lowKey = "low/long/mid/retrigger";
        const string highKey = "high/long/mid/retrigger";

        var lowTier = BuildTier(
            SidFontTierKinds.Filtered1v,
            sustainWave: 0x41,
            filtEnabled: true,
            filtMode: Gt2Constants.FilterLp,
            filtCutoff: 24,
            loss: 0.30f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [highKey] = 2.60f,
            });
        var highTier = BuildTier(
            SidFontTierKinds.Dry1v,
            sustainWave: 0x21,
            filtEnabled: false,
            loss: 0.35f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [lowKey] = 2.60f,
            });

        var lowCell = new SidFontCell { Register = "low", Duration = "long", Tiers = [lowTier] };
        var highCell = new SidFontCell { Register = "high", Duration = "long", Tiers = [highTier] };
        var entry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            GmProgram = 0,
            Cells = [lowCell, highCell],
        };

        var phrases = new List<PhraseCellObservation>
        {
            new([(lowKey, lowCell, lowTier, 48.0)], PrecededByRest: false, TotalWeight: 48.0, ObservationDurationsSec: null),
            new([(highKey, highCell, highTier, 48.0)], PrecededByRest: true, TotalWeight: 48.0, ObservationDurationsSec: null),
        };

        var resolved = SidFontAutotuneHook.SolveTrackPhraseViterbi(entry, phrases, lambdaBudget: 0.18, phraseHeadrooms: null);

        Assert.Equal(2, resolved.Count);
        Assert.Equal(lowKey, resolved[0].CellKey);
        Assert.Equal(highKey, resolved[1].CellKey);
    }

    [Fact]
    public void PhraseViterbi_BlocksMidPhraseInstrumentKindSwitch_WhenNoRestPrecedes()
    {
        const string dryKey = "mid/long/mid/retrigger";
        const string filtKey = "low/long/mid/retrigger";

        var dryTier = BuildTier(
            SidFontTierKinds.Dry1v,
            sustainWave: 0x21,
            filtEnabled: false,
            loss: 0.30f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [filtKey] = 3.50f,
            });
        var filtTier = BuildTier(
            SidFontTierKinds.Filtered1v,
            sustainWave: 0x41,
            filtEnabled: true,
            filtMode: Gt2Constants.FilterLp,
            filtCutoff: 24,
            loss: 0.30f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [dryKey] = 3.50f,
            });

        var dryCell = new SidFontCell { Register = "mid", Duration = "long", Tiers = [dryTier] };
        var filtCell = new SidFontCell { Register = "low", Duration = "long", Tiers = [filtTier] };
        var entry = new SidFontEntry
        {
            Id = "gm:042",
            Name = "Cello",
            GmProgram = 42,
            Cells = [dryCell, filtCell],
        };

        var phrases = new List<PhraseCellObservation>
        {
            new([(dryKey, dryCell, dryTier, 48.0)], PrecededByRest: false, TotalWeight: 48.0, ObservationDurationsSec: null),
            new([(filtKey, filtCell, filtTier, 48.0)], PrecededByRest: false, TotalWeight: 48.0, ObservationDurationsSec: null),
        };

        var resolved = SidFontAutotuneHook.SolveTrackPhraseViterbi(entry, phrases, lambdaBudget: 0.18, phraseHeadrooms: null);

        Assert.Equal(2, resolved.Count);
        Assert.Equal(resolved[0].Tier.Kind, resolved[1].Tier.Kind);
        Assert.Equal(resolved[0].Tier.NeedsFilter, resolved[1].Tier.NeedsFilter);
    }

    [Fact]
    public void PhraseViterbi_EnforcesPhraseHeadroomCeiling_AndAvoidsUnplayableTier()
    {
        const string oneVoiceKey = "mid/long/mid/retrigger";
        const string twoVoiceKey = "low/long/mid/retrigger";

        var oneVoiceTier = BuildTier(
            SidFontTierKinds.Dry1v,
            sustainWave: 0x21,
            filtEnabled: false,
            loss: 0.80f,
            crossEvalMatrix: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [twoVoiceKey] = 1.10f,
            });
        var twoVoiceTier = new SidFontTier
        {
            Kind = SidFontTierKinds.CrossSid2v,
            Voices = 2,
            Chips = ["8580", "8580"],
            NeedsFilter = true,
            Loss = 0.25f,
            Layers =
            [
                BuildTier(SidFontTierKinds.Filtered1v, sustainWave: 0x41, filtEnabled: true, filtMode: Gt2Constants.FilterLp, filtCutoff: 24, loss: 0.25f).Layers[0],
                BuildTier(SidFontTierKinds.Dry1v, sustainWave: 0x21, filtEnabled: false, loss: 0.25f).Layers[0],
            ],
            CrossEvalMatrix = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                [oneVoiceKey] = 0.30f,
            },
        };

        var oneCell = new SidFontCell { Register = "mid", Duration = "long", Tiers = [oneVoiceTier] };
        var twoCell = new SidFontCell { Register = "low", Duration = "long", Tiers = [twoVoiceTier] };
        var entry = new SidFontEntry
        {
            Id = "gm:042",
            Name = "Cello",
            GmProgram = 42,
            Cells = [oneCell, twoCell],
        };

        var phrases = new List<PhraseCellObservation>
        {
            new([(twoVoiceKey, twoCell, twoVoiceTier, 48.0)], PrecededByRest: false, TotalWeight: 48.0, ObservationDurationsSec: null),
            new([(oneVoiceKey, oneCell, oneVoiceTier, 48.0)], PrecededByRest: false, TotalWeight: 48.0, ObservationDurationsSec: null),
        };
        var headrooms = new (int MaxVoices, int MaxVoicesPerChip)[] { (1, 1), (1, 1) };

        var resolved = SidFontAutotuneHook.SolveTrackPhraseViterbi(entry, phrases, lambdaBudget: 0.18, headrooms);

        Assert.Equal(2, resolved.Count);
        Assert.Equal(oneVoiceKey, resolved[0].CellKey);
        Assert.Equal(oneVoiceKey, resolved[1].CellKey);
    }

    [Fact]
    public void ChipPartitioner_SeparatesSameModeGroupsWithDivergentCutoffs()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "33", DominantProg = 33, RoleCh = 2, TotalActiveRows = 40, CentroidHz = 220, PrimaryFilterMode = Gt2Constants.FilterLp, PrimaryFilterCutoff = 0x06 },
                new ChipPartitionTask { SecId = 0, ProgKey = "12", DominantProg = 12, RoleCh = 1, TotalActiveRows = 40, CentroidHz = 440, PrimaryFilterMode = Gt2Constants.FilterLp, PrimaryFilterCutoff = 0x10 },
                new ChipPartitionTask { SecId = 0, ProgKey = "42", DominantProg = 42, RoleCh = 0, TotalActiveRows = 40, CentroidHz = 330, PrimaryFilterMode = Gt2Constants.FilterLp, PrimaryFilterCutoff = 0x80 },
            ]
        };

        var result = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 2, stereoStage: "orchestral");

        int chipBass = result.ChipAffinity[(0, "33")];
        int chipMarimba = result.ChipAffinity[(0, "12")];
        int chipBright = result.ChipAffinity[(0, "42")];
        Assert.Equal(chipBass, chipMarimba);
        Assert.NotEqual(chipBass, chipBright);
    }

    [Fact]
    public void ChipGlobalMaskBudget_ExclusivePerNoteOwner_NarrowsMaskToOwnChannelWithoutViterbi()
    {
        var tables = new SongTables();
        int fp1 = AppendStaticFilterProg(tables, Gt2Constants.FilterLp, res: 4, cutoff: 40, mask: 0x07);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "FilteredLead",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = fp1,
                IsPerNoteFilter = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 2,
                Name = "DryAccomp",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = 0,
                IsExplicitlyDryLayer = true,
                SidFontTierKind = SidFontTierKinds.Dry1v,
            },
        };

        const int totalRows = 8;
        var (chRows, chActiveEv) = AllocateTrackerBuffers(3, totalRows);
        var ev0 = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 72, R0 = 0, R1 = 8 };
        var ev1 = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 60, R0 = 0, R1 = 8 };
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x64, Inst = 2 };
        for (int r = 0; r < totalRows; r++)
        {
            chActiveEv[0][r] = ev0;
            chActiveEv[1][r] = ev1;
        }

        var origInstFp = new Dictionary<int, int> { [1] = fp1 };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: null);

        Assert.True(instruments[0].FtPtr > 0);
        Assert.Equal(0x01, tables.FtR[instruments[0].FtPtr - 1] & 0x07);
        // Verify no higher-channel 0x0A command overrides the narrowed 0x01 mask on row 0 in GT2 c0->c1->c2 tick order.
        for (int c = 0; c < 3; c++)
            Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[c][0].Cmd);
    }

    [Fact]
    public void ChipGlobalMaskBudget_TwoCompatibleFilteredVoices_GetsUnionMask0x03AndExcludesDryCh2()
    {
        var tables = new SongTables();
        int fp1 = AppendStaticFilterProg(tables, Gt2Constants.FilterLp, res: 4, cutoff: 48, mask: 0x07);
        int fp2 = AppendStaticFilterProg(tables, Gt2Constants.FilterLp, res: 4, cutoff: 52, mask: 0x07);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "CompatFiltA",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = fp1,
                IsPerNoteFilter = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 2,
                Name = "CompatFiltB",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = fp2,
                IsPerNoteFilter = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 3,
                Name = "DryVoiceCh2",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = 0,
                IsExplicitlyDryLayer = true,
                SidFontTierKind = SidFontTierKinds.Dry1v,
            },
        };

        const int totalRows = 8;
        var (chRows, chActiveEv) = AllocateTrackerBuffers(3, totalRows);
        var ev0 = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 72, R0 = 0, R1 = 8 };
        var ev1a = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 67, R0 = 0, R1 = 4 };
        var ev1b = new QuantizedEvent { Id = 4, Trk = 1, Pitch = 69, R0 = 4, R1 = 8 };
        var ev2 = new QuantizedEvent { Id = 3, Trk = 2, Pitch = 48, R0 = 0, R1 = 8 };
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x6B, Inst = 2 };
        chRows[1][4] = new TrackerRow { Note = 0x6D, Inst = 2 };
        chRows[2][0] = new TrackerRow { Note = 0x58, Inst = 3 };
        for (int r = 0; r < totalRows; r++)
        {
            chActiveEv[0][r] = ev0;
            chActiveEv[1][r] = r < 4 ? ev1a : ev1b;
            chActiveEv[2][r] = ev2;
        }

        var origInstFp = new Dictionary<int, int> { [1] = fp1, [2] = fp2 };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: null);

        // On simultaneous row 0, Ch0 wins the single hardware filter with union mask 0x03 (both Ch0 & Ch1 filtered, Ch2 dry).
        int r0InstCh0 = chRows[0][0].Inst;
        Assert.InRange(r0InstCh0, 1, instruments.Count);
        Assert.True(instruments[r0InstCh0 - 1].FtPtr > 0);
        Assert.Equal(0x03, tables.FtR[instruments[r0InstCh0 - 1].FtPtr - 1] & 0x07);
        for (int c = 0; c < 3; c++)
            Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[c][0].Cmd);

        // On staggered row 4 (while Ch0 sustains inst #1), Ch1 triggers inst #2 with union mask 0x03
        // so it keeps Ch0 filtered without clearing bit 0 and keeps Ch2 dry (bit 2 clear).
        int r4InstCh1 = chRows[1][4].Inst;
        Assert.InRange(r4InstCh1, 1, instruments.Count);
        Assert.True(instruments[r4InstCh1 - 1].FtPtr > 0);
        Assert.Equal(0x03, tables.FtR[instruments[r4InstCh1 - 1].FtPtr - 1] & 0x07);
    }

    [Fact]
    public void ChipGlobalMaskBudget_MultiChipSharedPerNoteInst_ClonesPerChipWithoutCorruptingOtherChip()
    {
        var tables = new SongTables();
        int fpShared = AppendStaticFilterProg(tables, Gt2Constants.FilterLp, res: 4, cutoff: 40, mask: 0x07);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "SharedPerNote",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = fpShared,
                IsPerNoteFilter = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 2,
                Name = "DryCompanion",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = 0,
                IsExplicitlyDryLayer = true,
                SidFontTierKind = SidFontTierKinds.Dry1v,
            },
        };

        const int totalRows = 8;
        var (chRows, chActiveEv) = AllocateTrackerBuffers(6, totalRows);
        var evCh0 = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 72, R0 = 0, R1 = 8 };
        var evCh1 = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 60, R0 = 0, R1 = 8 };
        var evCh3 = new QuantizedEvent { Id = 3, Trk = 2, Pitch = 55, R0 = 0, R1 = 8 };
        var evCh4 = new QuantizedEvent { Id = 4, Trk = 3, Pitch = 76, R0 = 0, R1 = 8 };

        // Chip 0: lc=0 plays SharedPerNote (#1), lc=1 plays Dry1v (#2) -> needs mask 0x01.
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        chRows[1][0] = new TrackerRow { Note = 0x64, Inst = 2 };
        // Chip 1: lc=0 (ch3) plays Dry1v (#2), lc=1 (ch4) plays SharedPerNote (#1) -> needs mask 0x02.
        chRows[3][0] = new TrackerRow { Note = 0x5F, Inst = 2 };
        chRows[4][0] = new TrackerRow { Note = 0x74, Inst = 1 };

        for (int r = 0; r < totalRows; r++)
        {
            chActiveEv[0][r] = evCh0;
            chActiveEv[1][r] = evCh1;
            chActiveEv[3][r] = evCh3;
            chActiveEv[4][r] = evCh4;
        }

        var origInstFp = new Dictionary<int, int> { [1] = fpShared };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, chipChTuple: (0, 1, 2), dryTwinFallbacks: null);
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, chipChTuple: (3, 4, 5), dryTwinFallbacks: null);

        int instCh0 = chRows[0][0].Inst;
        int instCh4 = chRows[4][0].Inst;
        Assert.InRange(instCh0, 1, instruments.Count);
        Assert.InRange(instCh4, 1, instruments.Count);
        Assert.NotEqual(instCh0, instCh4);

        int fpCh0 = instruments[instCh0 - 1].FtPtr;
        int fpCh4 = instruments[instCh4 - 1].FtPtr;
        Assert.True(fpCh0 > 0);
        Assert.True(fpCh4 > 0);
        Assert.Equal(0x01, tables.FtR[fpCh0 - 1] & 0x07);
        Assert.Equal(0x02, tables.FtR[fpCh4 - 1] & 0x07);
        for (int c = 0; c < 6; c++)
            Assert.NotEqual(Gt2Constants.CmdSetFilterPtr, chRows[c][0].Cmd);
    }

    [Fact]
    public void ChipGlobalMaskBudget_FullNoteSpanBeyond16RowsAndTonePortaLegato_ProtectsLateDryVoice()
    {
        var tables = new SongTables();
        int fpLead = AppendStaticFilterProg(tables, Gt2Constants.FilterLp, res: 4, cutoff: 42, mask: 0x07);
        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "LongSustainedLead",
                Ad = 0x09,
                Sr = 0xD8,
                FtPtr = fpLead,
                IsPerNoteFilter = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 2,
                Name = "LateDryCh1",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = 0,
                IsExplicitlyDryLayer = true,
                SidFontTierKind = SidFontTierKinds.Dry1v,
            },
        };

        const int totalRows = 32;
        var (chRows, chActiveEv) = AllocateTrackerBuffers(3, totalRows);
        var ev0 = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 72, R0 = 0, R1 = 32 };
        var ev1 = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 60, R0 = 20, R1 = 32 };
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        // Tone-portamento legato slide at row 8 does not retrigger ins.FtPtr and must NOT end the scan horizon.
        chRows[0][8] = new TrackerRow { Note = 0x72, Inst = 0, Cmd = Gt2Constants.CmdTonePorta, Data = 0x08 };
        // Dry voice enters on Ch1 at row 20 (well beyond the old 16-row cutoff).
        chRows[1][20] = new TrackerRow { Note = 0x64, Inst = 2 };
        for (int r = 0; r < totalRows; r++)
            chActiveEv[0][r] = ev0;
        for (int r = 20; r < totalRows; r++)
            chActiveEv[1][r] = ev1;

        var origInstFp = new Dictionary<int, int> { [1] = fpLead };
        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: null);

        Assert.True(instruments[0].FtPtr > 0);
        Assert.Equal(0x01, tables.FtR[instruments[0].FtPtr - 1] & 0x07);
    }

    [Fact]
    public void EqualFootedPercussion_FilteredDrumCompetesInViterbiAndSwapsToDryTwinWhenOutvoted()
    {
        var tables = new SongTables();
        int fpMel = AppendStaticFilterProg(tables, Gt2Constants.FilterLp, res: 5, cutoff: 40, mask: 0x07);
        int fpDrum = AppendStaticFilterProg(tables, Gt2Constants.FilterHp, res: 4, cutoff: 180, mask: 0x07);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "MelodicFiltered",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = fpMel,
                IsPerNoteFilter = true,
                IsAutotunedMelodic = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 2,
                Name = "MelodicDryTwin",
                Ad = 0x09,
                Sr = 0xA8,
                FtPtr = 0,
                IsAutotunedMelodic = true,
                IsExplicitlyDryLayer = true,
                SidFontTierKind = SidFontTierKinds.Dry1v,
            },
            new()
            {
                Id = 3,
                Name = "FilteredDrum",
                Ad = 0x05,
                Sr = 0x45,
                FtPtr = fpDrum,
                IsPerNoteFilter = true,
                IsAutotunedPerc = true,
                SidFontTierKind = SidFontTierKinds.Filtered1v,
            },
            new()
            {
                Id = 4,
                Name = "DrumDryTwin",
                Ad = 0x05,
                Sr = 0x45,
                FtPtr = 0,
                IsAutotunedPerc = true,
                IsExplicitlyDryLayer = true,
                SidFontTierKind = SidFontTierKinds.Dry1v,
            },
        };

        const int totalRows = 32;
        var (chRows, chActiveEv) = AllocateTrackerBuffers(3, totalRows);

        var evMel = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 72, R0 = 0, R1 = 16 };
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        for (int r = 0; r < 16; r++)
            chActiveEv[0][r] = evMel;
        chRows[0][16] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var evDrumContested = new QuantizedEvent { Id = 2, Trk = 1, Pitch = 60, R0 = 4, R1 = 8, IsDrum = true, RawDrumNote = 38 };
        chRows[1][4] = new TrackerRow { Note = 0x60, Inst = 3 };
        for (int r = 4; r < 8; r++)
            chActiveEv[1][r] = evDrumContested;
        chRows[1][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var evDrumSolo = new QuantizedEvent { Id = 3, Trk = 1, Pitch = 60, R0 = 24, R1 = 28, IsDrum = true, RawDrumNote = 38 };
        chRows[1][24] = new TrackerRow { Note = 0x60, Inst = 3 };
        for (int r = 24; r < 28; r++)
            chActiveEv[1][r] = evDrumSolo;
        chRows[1][28] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpMel, [3] = fpDrum };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 3.0),
            [3] = new(4, 0.4),
        };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        // Contested row 4: drum loses to long melodic owner and swaps to DrumDryTwin (#4).
        Assert.Equal((byte)4, chRows[1][4].Inst);
        // Original filtered drum instrument (#3) must NOT have its FtPtr zeroed.
        Assert.True(instruments[2].FtPtr > 0);
        // Solo row 24: drum owns chip filter and retains filtered inst #3.
        Assert.Equal((byte)3, chRows[1][24].Inst);
    }

    [Fact]
    public void PhraseSegmenter_PopulatesPercEventCountAudibleRowsAndDensity()
    {
        const int totalRows = 64;
        const int barRows = 8;
        const double secPerRow = 0.08;

        var events = new List<QuantizedEvent>();
        int id = 1;
        // Continuous melodic track across all 8 bars (rows 0..63).
        for (int b = 0; b < 8; b++)
        {
            int r0 = b * barRows;
            events.Add(new QuantizedEvent
            {
                Id = id++,
                Trk = 0,
                Prog = 0,
                Pitch = 64,
                R0 = r0,
                R1 = r0 + 6,
                Vel = 96,
                Dyn = 0.85,
            });
        }

        // Percussion concentrated in bars 0..3 (rows 0..31), completely silent in bars 4..7 (rows 32..63).
        var percEvents = new List<QuantizedEvent>();
        for (int b = 0; b < 4; b++)
        {
            int r0 = b * barRows;
            percEvents.Add(new QuantizedEvent
            {
                Id = id++,
                Trk = 9,
                Pitch = 36,
                R0 = r0,
                R1 = r0 + 2,
                Vel = 100,
                Dyn = 0.90,
                IsDrum = true,
                RawDrumNote = 36,
            });
            percEvents.Add(new QuantizedEvent
            {
                Id = id++,
                Trk = 9,
                Pitch = 38,
                R0 = r0 + 4,
                R1 = r0 + 6,
                Vel = 95,
                Dyn = 0.85,
                IsDrum = true,
                RawDrumNote = 38,
            });
        }

        var phrases = PhraseSegmenter.SegmentPhrases(
            events, totalRows, barRows, secPerRow, sf2Path: null, percEvents: percEvents);

        Assert.Equal(2, phrases.Count);

        var percPhrase = phrases[0];
        Assert.Equal(0, percPhrase.StartRow);
        Assert.Equal(32, percPhrase.EndRow);
        Assert.True(percPhrase.HasPercussion);
        Assert.Equal(8, percPhrase.PercEventCount);
        Assert.Equal(16, percPhrase.PercAudibleRows);
        Assert.Equal(0.5, percPhrase.PercDensity, 6);

        var nonPercPhrase = phrases[1];
        Assert.Equal(32, nonPercPhrase.StartRow);
        Assert.Equal(64, nonPercPhrase.EndRow);
        Assert.False(nonPercPhrase.HasPercussion);
        Assert.Equal(0, nonPercPhrase.PercEventCount);
        Assert.Equal(0, nonPercPhrase.PercAudibleRows);
        Assert.Equal(0.0, nonPercPhrase.PercDensity);
    }

    [Fact]
    public void SongMixPostOptimizer_NormalizedMixScoreAndPerPhraseCloning()
    {
        // (a) Normalized mix score invariants & distortion sensitivity
        const int sampleRate = 22050;
        var refMono = new float[sampleRate];
        var refLeadMono = new float[sampleRate];
        var distortedSidMono = new float[sampleRate];

        for (int i = 0; i < sampleRate; i++)
        {
            double t = i / (double)sampleRate;
            float lead = 0.30f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * t));
            float accomp = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 220.0 * t))
                + 0.15f * MathF.Sin((float)(2.0 * Math.PI * 660.0 * t));
            refLeadMono[i] = lead;
            refMono[i] = lead + accomp;
        }

        var cleanScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            refMono, refMono, refLeadMono, refLeadMono, sampleRate);

        Assert.True(cleanScore.Total < 0.02, $"Expected clean self-score Total < 0.02, got {cleanScore.Total:F5}.");
        Assert.InRange(cleanScore.ChromaLoss, 0.0, 1.0);
        Assert.InRange(cleanScore.MultiBandSpectralBalanceLoss, 0.0, 1.0);
        Assert.InRange(cleanScore.Erb2DContrastLoss, 0.0, 1.0);
        Assert.InRange(cleanScore.LeadAccompSeparationLoss, 0.0, 1.0);
        Assert.InRange(cleanScore.RefRelativeDcAndPeakPenalty, 0.0, 1.0);
        double expectedCleanTotal =
            0.30 * cleanScore.ChromaLoss
            + 0.25 * cleanScore.MultiBandSpectralBalanceLoss
            + 0.25 * cleanScore.Erb2DContrastLoss
            + 0.15 * cleanScore.LeadAccompSeparationLoss
            + 0.05 * cleanScore.RefRelativeDcAndPeakPenalty;
        Assert.Equal(expectedCleanTotal, cleanScore.Total, 10);

        // Distorted signal: octave/semitone shift + high-frequency tilt + DC offset + hard clipping + flat lead.
        var flatLead = new float[sampleRate];
        for (int i = 0; i < sampleRate; i++)
        {
            double t = i / (double)sampleRate;
            float shifted = 1.80f * MathF.Sin((float)(2.0 * Math.PI * 1864.66 * t))
                + 0.70f * MathF.Sin((float)(2.0 * Math.PI * 3729.31 * t))
                + 0.35f;
            distortedSidMono[i] = Math.Clamp(shifted, -1.0f, 1.0f);
            flatLead[i] = 0.05f * distortedSidMono[i];
        }

        var distortedScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            refMono, distortedSidMono, refLeadMono, flatLead, sampleRate);

        Assert.InRange(distortedScore.ChromaLoss, 0.0, 1.0);
        Assert.InRange(distortedScore.MultiBandSpectralBalanceLoss, 0.0, 1.0);
        Assert.InRange(distortedScore.Erb2DContrastLoss, 0.0, 1.0);
        Assert.InRange(distortedScore.LeadAccompSeparationLoss, 0.0, 1.0);
        Assert.InRange(distortedScore.RefRelativeDcAndPeakPenalty, 0.0, 1.0);
        double expectedDistortedTotal =
            0.30 * distortedScore.ChromaLoss
            + 0.25 * distortedScore.MultiBandSpectralBalanceLoss
            + 0.25 * distortedScore.Erb2DContrastLoss
            + 0.15 * distortedScore.LeadAccompSeparationLoss
            + 0.05 * distortedScore.RefRelativeDcAndPeakPenalty;
        Assert.Equal(expectedDistortedTotal, distortedScore.Total, 10);
        Assert.True(distortedScore.ChromaLoss > cleanScore.ChromaLoss + 0.30);
        Assert.True(distortedScore.MultiBandSpectralBalanceLoss > cleanScore.MultiBandSpectralBalanceLoss + 0.30);
        Assert.True(distortedScore.Erb2DContrastLoss > cleanScore.Erb2DContrastLoss + 0.20);
        Assert.True(distortedScore.LeadAccompSeparationLoss > cleanScore.LeadAccompSeparationLoss + 0.10);
        Assert.True(distortedScore.RefRelativeDcAndPeakPenalty > cleanScore.RefRelativeDcAndPeakPenalty + 0.50);
        Assert.True(distortedScore.Total > cleanScore.Total + 0.30);

        // NaN guard: non-finite samples must not propagate NaN into MixScoreBreakdown.
        var nanAudio = (float[])refMono.Clone();
        nanAudio[0] = float.NaN;
        var nanScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            nanAudio, refMono, refLeadMono, refLeadMono, sampleRate);
        Assert.True(double.IsFinite(nanScore.Total));

        // (b) Per-phrase instrument cloning isolation (even with 71 pre-pruner base slots present!)
        var instruments = new List<InstrumentDef>();
        for (int b = 1; b <= 71; b++)
            instruments.Add(new InstrumentDef { Id = b, Name = $"StaticBase{b}", Ad = 0x09, Sr = 0x88 });
        var origInst = new InstrumentDef
        {
            Id = 72,
            Name = "SharedLead",
            Ad = 0x09,
            Sr = 0xA8,
            FtPtr = 5,
            IsPerNoteFilter = true,
        };
        var dryTwin = new InstrumentDef
        {
            Id = 73,
            Name = "SharedLeadDry",
            Ad = 0x09,
            Sr = 0x88,
            FtPtr = 0,
            IsExplicitlyDryLayer = true,
        };
        instruments.Add(origInst);
        instruments.Add(dryTwin);
        var dryFb = new Stage3Fx.DryTwinFallback(73, 0.85);
        var dryTwinMap = new Dictionary<int, Stage3Fx.DryTwinFallback> { [72] = dryFb };

        var evPhrase0 = new QuantizedEvent { Id = 10, Trk = 0, Pitch = 64, R0 = 0, R1 = 8 };
        var evPhrase1 = new QuantizedEvent { Id = 11, Trk = 0, Pitch = 67, R0 = 16, R1 = 24 };
        var phrase0 = new MusicalPhrase { Index = 0, StartRow = 0, EndRow = 16, Events = [evPhrase0] };

        var instToTrack = new Dictionary<int, int> { [72] = 0 };
        var instToChip = new Dictionary<int, int> { [72] = 0 };
        var eventInstMap = new Dictionary<int, int> { [10] = 72, [11] = 72 };
        var instPhrases = new Dictionary<int, HashSet<int>> { [72] = [0, 1] };

        int cloneId = SongMixPostOptimizer.CloneInstrumentForPhrase(
            origId: 72,
            trackIndex: 0,
            chipIdx: 0,
            phrase: phrase0,
            instruments,
            dryTwinMap,
            instToTrack,
            instToChip,
            eventInstMap,
            instPhrases);

        Assert.Equal(74, cloneId);
        Assert.Equal(74, instruments.Count);

        instruments[cloneId - 1].Sr = 0x44;
        instruments[cloneId - 1].FtPtr = 99;

        Assert.Equal(cloneId, eventInstMap[evPhrase0.Id]);
        Assert.Equal(72, eventInstMap[evPhrase1.Id]);
        Assert.True(dryTwinMap.TryGetValue(cloneId, out var inheritedDryFb));
        Assert.Equal(dryFb, inheritedDryFb);
        Assert.Equal((byte)0xA8, instruments[71].Sr);
        Assert.Equal(5, instruments[71].FtPtr);
        Assert.DoesNotContain(0, instPhrases[72]);
        Assert.Contains(1, instPhrases[72]);
        Assert.Equal([0], [.. instPhrases[cloneId]]);

        // (c) R1: ResolveBaselineSectionId honors non-uniform BaselineAutotuneResult.Sections over fixed 4*BarRows grid.
        var nonUniformSections = new List<(int R0, int R1)> { (0, 20), (20, 96), (96, 140) };
        Assert.Equal(0, SongMixPostOptimizer.ResolveBaselineSectionId(10, barRows: 16, nonUniformSections));
        Assert.Equal(1, SongMixPostOptimizer.ResolveBaselineSectionId(25, barRows: 16, nonUniformSections));
        Assert.Equal(2, SongMixPostOptimizer.ResolveBaselineSectionId(110, barRows: 16, nonUniformSections));

        // (d) R2: BuildInstrumentPhraseMap reserves active PercInstMap IDs in the 63-instrument clone ceiling.
        var fullInstruments = new List<InstrumentDef>();
        for (int i = 1; i <= 140; i++)
            fullInstruments.Add(new InstrumentDef { Id = i, Name = $"I{i}", Ad = 0x09, Sr = 0x88 });
        var melEvents = new List<QuantizedEvent>();
        var melEvMap = new Dictionary<int, int>();
        for (int m = 0; m < 55; m++)
        {
            int iid = 72 + m;
            melEvents.Add(new QuantizedEvent { Id = 100 + m, Trk = m % 3, Pitch = 60, R0 = 0, R1 = 8 });
            melEvMap[100 + m] = iid;
        }
        var percMap = new Dictionary<int, int>();
        for (int d = 0; d < 8; d++)
            percMap[36 + d] = 127 + d; // 55 melodic + 8 perc = 63 active instruments (at GT2 ceiling!)

        var densePhrase = new MusicalPhrase { Index = 0, StartRow = 0, EndRow = 16, Events = melEvents };
        var denseInstPhrases = SongMixPostOptimizer.BuildInstrumentPhraseMap(
            [densePhrase], melEvMap, fullInstruments, new Dictionary<int, Stage3Fx.DryTwinFallback>(), percMap);
        Assert.Equal(63, denseInstPhrases.Count);
        // Explicit maxInstruments: Gt2Constants.MaxInstruments still enforces the cap when requested:
        int blockedClone = SongMixPostOptimizer.CloneInstrumentForPhrase(
            origId: 72, trackIndex: 0, chipIdx: 0, densePhrase,
            fullInstruments, new Dictionary<int, Stage3Fx.DryTwinFallback>(),
            new Dictionary<int, int>(), new Dictionary<int, int>(), melEvMap, denseInstPhrases,
            maxInstruments: Gt2Constants.MaxInstruments);
        Assert.Equal(0, blockedClone);

        // Default maxInstruments is now byte.MaxValue (TablePruner compacts >63 at .sng export):
        int allowedAbove63 = SongMixPostOptimizer.CloneInstrumentForPhrase(
            origId: 72, trackIndex: 0, chipIdx: 0, densePhrase,
            fullInstruments, new Dictionary<int, Stage3Fx.DryTwinFallback>(),
            new Dictionary<int, int>(), new Dictionary<int, int>(), melEvMap, denseInstPhrases);
        Assert.Equal(141, allowedAbove63);
    }
}
