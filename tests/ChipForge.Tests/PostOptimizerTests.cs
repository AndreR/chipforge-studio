using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class PostOptimizerTests
{
    [Fact]
    public void ChipPartitioner_2Sid_SpectralClustering_SeparatesWarmAndBright()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "33", DominantProg = 33, RoleCh = 2, TotalActiveRows = 32, CentroidHz = 120.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "42", DominantProg = 42, RoleCh = 1, TotalActiveRows = 32, CentroidHz = 210.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "73", DominantProg = 73, RoleCh = 0, TotalActiveRows = 32, CentroidHz = 2200.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "80", DominantProg = 80, RoleCh = 0, TotalActiveRows = 32, CentroidHz = 3600.0 },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 2, stereoStage: "spectral");

        Assert.Equal(0, res.ChipAffinity[(0, "33")]);
        Assert.Equal(0, res.ChipAffinity[(0, "42")]);
        Assert.Equal(1, res.ChipAffinity[(0, "73")]);
        Assert.Equal(1, res.ChipAffinity[(0, "80")]);
        Assert.True(res.ChipCentroids[(0, 0)] < res.ChipCentroids[(1, 0)]);
    }

    [Fact]
    public void ChipPartitioner_3Sid_SpectralClustering_SeparatesLowMidHigh()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "33", DominantProg = 33, RoleCh = 2, TotalActiveRows = 24, CentroidHz = 110.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "38", DominantProg = 38, RoleCh = 2, TotalActiveRows = 24, CentroidHz = 150.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "48", DominantProg = 48, RoleCh = 1, TotalActiveRows = 24, CentroidHz = 680.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "52", DominantProg = 52, RoleCh = 1, TotalActiveRows = 24, CentroidHz = 820.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "73", DominantProg = 73, RoleCh = 0, TotalActiveRows = 24, CentroidHz = 2800.0 },
                new ChipPartitionTask { SecId = 0, ProgKey = "81", DominantProg = 81, RoleCh = 0, TotalActiveRows = 24, CentroidHz = 4100.0 },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 3, stereoStage: "spectral");

        Assert.Equal(0, res.ChipAffinity[(0, "33")]);
        Assert.Equal(0, res.ChipAffinity[(0, "38")]);
        Assert.Equal(1, res.ChipAffinity[(0, "48")]);
        Assert.Equal(1, res.ChipAffinity[(0, "52")]);
        Assert.Equal(2, res.ChipAffinity[(0, "73")]);
        Assert.Equal(2, res.ChipAffinity[(0, "81")]);
        Assert.True(res.ChipCentroids[(0, 0)] < res.ChipCentroids[(1, 0)]);
        Assert.True(res.ChipCentroids[(1, 0)] < res.ChipCentroids[(2, 0)]);
    }

    [Fact]
    public void ChipPartitioner_Orchestral_Cc10Panning_MapsLeftRightCenter()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "48", DominantProg = 48, RoleCh = 1, TotalActiveRows = 32, CentroidHz = 700.0, MeanPan = 20.0, HasExplicitPan = true },
                new ChipPartitionTask { SecId = 0, ProgKey = "49", DominantProg = 49, RoleCh = 1, TotalActiveRows = 32, CentroidHz = 750.0, MeanPan = 108.0, HasExplicitPan = true },
                new ChipPartitionTask { SecId = 0, ProgKey = "33", DominantProg = 33, RoleCh = 2, TotalActiveRows = 32, CentroidHz = 130.0, MeanPan = 64.0, HasExplicitPan = true },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 3, stereoStage: "orchestral");

        Assert.Equal(0, res.ChipAffinity[(0, "48")]);
        Assert.Equal(1, res.ChipAffinity[(0, "49")]);
        Assert.Equal(2, res.ChipAffinity[(0, "33")]);
    }

    [Fact]
    public void ChipPartitioner_3Sid_SeparatesIncompatibleFilterModes()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "0", DominantProg = 0, RoleCh = 1, TotalActiveRows = 120, CentroidHz = 520.0, PrimaryFilterMode = Gt2Constants.FilterLp },
                new ChipPartitionTask { SecId = 0, ProgKey = "42", DominantProg = 42, RoleCh = 1, TotalActiveRows = 80, CentroidHz = 540.0, PrimaryFilterMode = Gt2Constants.FilterLpBp },
                new ChipPartitionTask { SecId = 0, ProgKey = "41", DominantProg = 41, RoleCh = 0, TotalActiveRows = 70, CentroidHz = 560.0, PrimaryFilterMode = Gt2Constants.FilterBp },
                new ChipPartitionTask { SecId = 0, ProgKey = "33", DominantProg = 33, RoleCh = 2, TotalActiveRows = 90, CentroidHz = 140.0, PrimaryFilterMode = Gt2Constants.FilterLp },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 3, stereoStage: "spectral");

        // All LP voices share one chip, while LP+BP and BP each occupy their own dedicated chip.
        Assert.Equal(res.ChipAffinity[(0, "33")], res.ChipAffinity[(0, "0")]);
        Assert.NotEqual(res.ChipAffinity[(0, "0")], res.ChipAffinity[(0, "42")]);
        Assert.NotEqual(res.ChipAffinity[(0, "0")], res.ChipAffinity[(0, "41")]);
        Assert.NotEqual(res.ChipAffinity[(0, "42")], res.ChipAffinity[(0, "41")]);
    }

    [Fact]
    public void ChipPartitioner_2Sid_ThreeModes_GroupsSupersetBeforeDisjoint()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "lp", RoleCh = 2, TotalActiveRows = 100, CentroidHz = 200.0, PrimaryFilterMode = Gt2Constants.FilterLp },
                new ChipPartitionTask { SecId = 0, ProgKey = "lpbp", RoleCh = 1, TotalActiveRows = 100, CentroidHz = 400.0, PrimaryFilterMode = Gt2Constants.FilterLpBp },
                new ChipPartitionTask { SecId = 0, ProgKey = "bp", RoleCh = 0, TotalActiveRows = 100, CentroidHz = 600.0, PrimaryFilterMode = Gt2Constants.FilterBp },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 2, stereoStage: "spectral");

        // LP and BP are completely disjoint (Jaccard 1.0) so they must never share a chip.
        Assert.NotEqual(res.ChipAffinity[(0, "lp")], res.ChipAffinity[(0, "bp")]);
    }

    [Fact]
    public void ChipPartitioner_Orchestral_NoPan_SeparatesIncompatibleFilterModes()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "0", DominantProg = 0, RoleCh = 1, TotalActiveRows = 120, CentroidHz = 520.0, PrimaryFilterMode = Gt2Constants.FilterLp },
                new ChipPartitionTask { SecId = 0, ProgKey = "42", DominantProg = 42, RoleCh = 1, TotalActiveRows = 80, CentroidHz = 540.0, PrimaryFilterMode = Gt2Constants.FilterLpBp },
                new ChipPartitionTask { SecId = 0, ProgKey = "41", DominantProg = 41, RoleCh = 0, TotalActiveRows = 70, CentroidHz = 560.0, PrimaryFilterMode = Gt2Constants.FilterBp },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 3, stereoStage: "orchestral");

        Assert.NotEqual(res.ChipAffinity[(0, "0")], res.ChipAffinity[(0, "42")]);
        Assert.NotEqual(res.ChipAffinity[(0, "0")], res.ChipAffinity[(0, "41")]);
        Assert.NotEqual(res.ChipAffinity[(0, "42")], res.ChipAffinity[(0, "41")]);
    }

    [Fact]
    public void BackwardS0TopologyCheck_AdoptsS1Mode_WhenWithinPenaltyMargin()
    {
        var f0 = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterBp, FiltCutoff = 0x18, FiltRes = 2, FiltVoiceMask = 0x07 };
        var f1 = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x18, FiltRes = 2, FiltVoiceMask = 0x07 };
        var sectionFilters = new Dictionary<int, NativeFilterSpec>
        {
            [0] = f0,
            [1] = f1,
        };

        // S0 BP loss = 0.100 (+ 0.040 mode-switch penalty = 0.140), S0 LP loss = 0.115 (+ 0.000 = 0.115)
        RustAutotuneHook.ApplyBackwardS0TopologyCheck(
            sectionFilters,
            [0, 1],
            cand => cand.FiltMode == Gt2Constants.FilterBp ? 0.100f : 0.115f,
            is6581: false);

        Assert.Equal(Gt2Constants.FilterLp, sectionFilters[0].FiltMode);
    }

    [Fact]
    public void Bidirectional3PointBridgeCheck_SmoothsShortInteriorBridge()
    {
        var fNeighbor = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x1A, FiltRes = 2, FiltVoiceMask = 0x07 };
        var fBridgeDip = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x10, FiltRes = 2, FiltVoiceMask = 0x07 };
        var sectionFilters = new Dictionary<int, NativeFilterSpec>
        {
            [0] = fNeighbor,
            [1] = fBridgeDip,
            [2] = fNeighbor,
        };
        var sections = new List<(int R0, int R1)>
        {
            (0, 128),
            (128, 176), // 48 rows <= 64
            (176, 304),
        };

        // Neighbor cutoff loss is within +0.030 of bridge dip loss -> adopt neighbor filter
        RustAutotuneHook.ApplyBidirectional3PointBridgeCheck(
            sectionFilters,
            [0, 1, 2],
            sections,
            (secId, cand) => cand.FiltCutoff == 0x10 ? 0.100f : 0.118f);

        Assert.Equal((byte)0x1A, sectionFilters[1].FiltCutoff);
    }

    [Fact]
    public void SzymkiewiczSimpsonAndCutoffJumpPenalty_BehaveAsExpected()
    {
        float wFull = RustAutotuneHook.ComputeSzymkiewiczSimpsonOverlapWeight(
            new HashSet<int> { 40, 48 },
            new HashSet<int> { 40, 48, 73 });
        float wDisjoint = RustAutotuneHook.ComputeSzymkiewiczSimpsonOverlapWeight(
            new HashSet<int> { 40 },
            new HashSet<int> { 73 });

        Assert.Equal(1.00f, wFull, 3);
        Assert.Equal(0.45f, wDisjoint, 3);

        var prevF = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x18, FiltRes = 2, FiltVoiceMask = 0x03 };
        var smallJump = prevF with { FiltCutoff = 0x1C };
        var bigJump = prevF with { FiltCutoff = 0x90 };

        float penSmall = RustAutotuneHook.ComputeContinuityPenalty(prevF, smallJump, 1.0f, is6581: false);
        float penBig = RustAutotuneHook.ComputeContinuityPenalty(prevF, bigJump, 1.0f, is6581: false);

        Assert.Equal(0.0f, penSmall, 5);
        Assert.True(penBig > 0.020f);
    }

    [Fact]
    public void SidFontPostOptimizer_AlignsSectionFiltersAndEmitsExplicitBypass()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        var filtSpec = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x48,
            FiltRes = 2,
            FiltVoiceMask = 0x07,
        };
        int activeFtPtr = emitter.AppendFilterProgram(tables, in filtSpec, is6581: false);
        Assert.True(activeFtPtr > 0);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FilteredLead", Ad = 0x09, Sr = 0xA8, FtPtr = activeFtPtr, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryPluck", Ad = 0x06, Sr = 0x42, FtPtr = 0, IsPerNoteFilter = false },
        };

        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 32, Pitch = 60, Prog = 80, Progs = [80], IsMelodyRole = true },
            new() { Id = 2, R0 = 64, R1 = 96, Pitch = 64, Prog = 24, Progs = [24], IsMelodyRole = true },
        };
        var eventInstMap = new Dictionary<int, int>
        {
            [1] = 1, // Section 0 -> FilteredLead
            [2] = 2, // Section 1 -> DryPluck
        };
        var sections = new List<(int R0, int R1)>
        {
            (0, 64),
            (64, 128),
        };

        var req = new AutotuneRequest(
            ActiveCleanEvents: events,
            Instruments: instruments,
            Tables: tables,
            FxPtrs: new Dictionary<string, int>(),
            LoudnessProfileDict: new Dictionary<string, LoudnessProfileEntry>(),
            SecPerRow: 0.12,
            SidModel: "8580",
            BarRows: 16,
            Multispeed: 1,
            Brightness: 0.0,
            FilterRouting: "auto",
            ExtraRingmodProgs: new HashSet<int>(),
            PercEvents: [],
            NumSids: 1,
            SidModels: ["8580"],
            StereoStage: "spectral",
            Layering: false,
            MaxClustersOverride: null,
            CachedState: null,
            ReturnState: false);

        var lufsProfiles = new Dictionary<string, LoudnessProfileEntry>();
        var output = SidFontPostOptimizer.Optimize(
            req,
            sections,
            eventInstMap,
            instruments,
            tables,
            emitter,
            ["8580"],
            filterAllowed: true,
            canMeasureNativeLufs: false,
            lufsProfiles);

        Assert.NotNull(output.SectionFtPtrsByChip);
        Assert.Equal(activeFtPtr, output.SectionFtPtrsByChip![0][0]);

        int sec1BypassPtr = output.SectionFtPtrsByChip[0][1];
        Assert.True(sec1BypassPtr > 0);
        Assert.Equal(Gt2Constants.FilterLp, tables.FtL[sec1BypassPtr - 1]);
        Assert.Equal((byte)0x00, tables.FtR[sec1BypassPtr - 1]);
        Assert.Equal(Gt2Constants.TableEndJump, tables.FtL[sec1BypassPtr]);
        Assert.Equal((byte)0x00, tables.FtR[sec1BypassPtr]);
    }

    [Fact]
    public void ComputeContinuityPenalty_ReturnsExactUnscaledValues_WithoutDoubleCounting()
    {
        var lp = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x40, FiltRes = 2, FiltVoiceMask = 0x07 };
        var bp = lp with { FiltMode = Gt2Constants.FilterBp };
        var off = lp with { FiltEnabled = 0 };

        // Non-LP mode switch: exact 0.040f (no +0.015f double-counting)
        Assert.Equal(0.040f, RustAutotuneHook.ComputeContinuityPenalty(lp, bp, 1.0f, is6581: false), 5);
        // Recovering LP mode switch: exact 0.010f (no +0.015f double-counting)
        Assert.Equal(0.010f, RustAutotuneHook.ComputeContinuityPenalty(bp, lp, 1.0f, is6581: false), 5);
        // Enable/disable routing shock: exact 0.020f
        Assert.Equal(0.020f, RustAutotuneHook.ComputeContinuityPenalty(lp, off, 1.0f, is6581: false), 5);
        Assert.Equal(0.0f, RustAutotuneHook.ComputeContinuityPenalty(off, off, 1.0f, is6581: false), 5);

        // Large cutoff jump (> 0.65 octaves): only quadratic excess penalty, no extra +0.020f
        var prevF = lp with { FiltCutoff = 0x18 };
        var bigJump = lp with { FiltCutoff = 0x90 };
        double fcPrev = Math.Max(40.0, ChipPartitioner.CutoffByteToHz(prevF.FiltCutoff, is6581: false));
        double fcCur = Math.Max(40.0, ChipPartitioner.CutoffByteToHz(bigJump.FiltCutoff, is6581: false));
        double excess = Math.Abs(Math.Log2(fcCur / fcPrev)) - 0.65;
        float expected = (float)(0.020 * excess * excess);
        Assert.Equal(expected, RustAutotuneHook.ComputeContinuityPenalty(prevF, bigJump, 1.0f, is6581: false), 5);
    }

    [Fact]
    public void BackwardS0TopologyCheck_RejectsS1Mode_WhenLossExceedsPenaltyMargin()
    {
        var f0 = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterBp, FiltCutoff = 0x18, FiltRes = 2, FiltVoiceMask = 0x07 };
        var f1 = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x18, FiltRes = 2, FiltVoiceMask = 0x07 };
        var sectionFilters = new Dictionary<int, NativeFilterSpec> { [0] = f0, [1] = f1 };

        // S0 BP loss = 0.050 (+ 0.040 penalty = 0.090) < S0 LP loss = 0.120 -> keep BP
        RustAutotuneHook.ApplyBackwardS0TopologyCheck(
            sectionFilters,
            [0, 1],
            cand => cand.FiltMode == Gt2Constants.FilterBp ? 0.050f : 0.120f,
            is6581: false);

        Assert.Equal(Gt2Constants.FilterBp, sectionFilters[0].FiltMode);
    }

    [Fact]
    public void BackwardS0TopologyCheck_6581_Uses6581CutoffsAndIgnoresNaN()
    {
        var f0 = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterBp, FiltCutoff = 0x18, FiltRes = 2, FiltVoiceMask = 0x07 };
        var f1 = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x20, FiltRes = 2, FiltVoiceMask = 0x07 };
        var sectionFilters = new Dictionary<int, NativeFilterSpec> { [0] = f0, [1] = f1 };

        RustAutotuneHook.ApplyBackwardS0TopologyCheck(
            sectionFilters,
            [0, 1],
            cand =>
            {
                if (cand.FiltCutoff < 0x34)
                    return float.NaN;
                return cand.FiltMode == Gt2Constants.FilterLp && cand.FiltCutoff == 0x40 ? 0.080f : 0.150f;
            },
            is6581: true);

        Assert.Equal(Gt2Constants.FilterLp, sectionFilters[0].FiltMode);
        Assert.Equal((byte)0x40, sectionFilters[0].FiltCutoff);
    }

    [Fact]
    public void Bidirectional3PointBridgeCheck_RejectsSmoothing_OnExcessLossOrResonanceMismatch()
    {
        var fNeighbor = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x1A, FiltRes = 2, FiltVoiceMask = 0x07 };
        var fBridgeDip = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x10, FiltRes = 2, FiltVoiceMask = 0x07 };
        var sections = new List<(int R0, int R1)> { (0, 128), (128, 176), (176, 304) };

        // Case 1: Neighbor loss exceeds +0.030 margin -> reject
        var sfLossReject = new Dictionary<int, NativeFilterSpec> { [0] = fNeighbor, [1] = fBridgeDip, [2] = fNeighbor };
        RustAutotuneHook.ApplyBidirectional3PointBridgeCheck(
            sfLossReject, [0, 1, 2], sections,
            (secId, cand) => cand.FiltCutoff == 0x10 ? 0.100f : 0.150f);
        Assert.Equal((byte)0x10, sfLossReject[1].FiltCutoff);

        // Case 2: Neighbor FiltRes differs by > 2 -> reject
        var fNeighborHighRes = fNeighbor with { FiltRes = 7 };
        var sfResReject = new Dictionary<int, NativeFilterSpec> { [0] = fNeighbor, [1] = fBridgeDip, [2] = fNeighborHighRes };
        RustAutotuneHook.ApplyBidirectional3PointBridgeCheck(
            sfResReject, [0, 1, 2], sections,
            (secId, cand) => 0.100f);
        Assert.Equal((byte)0x10, sfResReject[1].FiltCutoff);

        // Case 3: Symmetry - picks better of fp vs fn
        var fPrevBetter = fNeighbor with { FiltCutoff = 0x18 };
        var fNextWorse = fNeighbor with { FiltCutoff = 0x1B };
        var sfSym = new Dictionary<int, NativeFilterSpec> { [0] = fPrevBetter, [1] = fBridgeDip, [2] = fNextWorse };
        RustAutotuneHook.ApplyBidirectional3PointBridgeCheck(
            sfSym, [0, 1, 2], sections,
            (secId, cand) => cand.FiltCutoff == 0x18 ? 0.085f : (cand.FiltCutoff == 0x1B ? 0.115f : 0.100f));
        Assert.Equal((byte)0x18, sfSym[1].FiltCutoff);
    }

    [Fact]
    public unsafe void ApplyCrossSectionTimbreConsistency_SeparatesShortLong_AndDistinguishesPtFields()
    {
        var filt = new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x40, FiltRes = 2, FiltVoiceMask = 0x07 };
        var gBase = new NativeSidGenome { Ad = 0x09, Sr = 0xA8, GateTimer = 2, FirstWave = 0x41, PtInit = 0x0100, WtLen = 1, WtLoop = 0, PtLen = 1, PtLoop = 0 };
        gBase.WtWave[0] = 0x41;
        gBase.PtL[0] = 0x10;
        gBase.PtR[0] = 0x20;

        var gAltPt = gBase;
        gAltPt.PtL[0] = 0x80; // Only differs in PtL (previously missing from GenomeSig)
        gAltPt.RingModRatio = 1.5f;

        var gShort = new NativeSidGenome { Ad = 0x04, Sr = 0x22, GateTimer = 1, FirstWave = 0x11, PtInit = 0x0200, WtLen = 1, WtLoop = 0 };
        gShort.WtWave[0] = 0x11;

        var eLongSec0 = new RustAutotuneHook.OptimizedGroupEntry
        {
            ProgKey = "80", Progs = [80], ShortOrLong = "long", BaseProg = 80,
            RefWavs = [new float[16]], Samples = [new NativeNoteSample { MidiPitch = 60, GateSec = 0.5f, VelocityDyn = 0.8f }],
            SectionIds = [0], FilterUsed = filt, Genome = gBase, RoleCh = 0, ChipIdx = 0, NoteCount = 4
        };
        var eLongSec1 = new RustAutotuneHook.OptimizedGroupEntry
        {
            ProgKey = "80", Progs = [80], ShortOrLong = "long", BaseProg = 80,
            RefWavs = [new float[16]], Samples = [new NativeNoteSample { MidiPitch = 60, GateSec = 0.5f, VelocityDyn = 0.8f }],
            SectionIds = [1], FilterUsed = filt, Genome = gAltPt, RoleCh = 0, ChipIdx = 0, NoteCount = 4
        };
        var eShortSec2 = new RustAutotuneHook.OptimizedGroupEntry
        {
            ProgKey = "80", Progs = [80], ShortOrLong = "short", BaseProg = 80,
            RefWavs = [new float[16]], Samples = [new NativeNoteSample { MidiPitch = 60, GateSec = 0.1f, VelocityDyn = 0.8f }],
            SectionIds = [2], FilterUsed = filt, Genome = gShort, RoleCh = 0, ChipIdx = 0, NoteCount = 4
        };

        RustAutotuneHook.ApplyCrossSectionTimbreConsistency(
            [eLongSec0, eLongSec1, eShortSec2],
            (entry, candG) => candG.PtL[0] == 0x80 ? 0.050f : 0.100f);

        // Long entries unified to gAltPt (lower loss and distinguished by PtL/RingModRatio)
        var res0 = eLongSec0.Genome;
        var res1 = eLongSec1.Genome;
        Assert.Equal((byte)0x80, res0.PtL[0]);
        Assert.Equal((byte)0x80, res1.PtL[0]);
        // Short entry was NOT merged/overwritten by long group
        Assert.Equal((byte)0x04, eShortSec2.Genome.Ad);
    }

    [Fact]
    public void SidFontPostOptimizer_ProtectsActiveMidFilterFromBypass_AndDrySectionsFromBridge()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        var lpSpec = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x48, FiltRes = 2, FiltVoiceMask = 0x07 };
        int lpPtr = emitter.AppendFilterProgram(tables, in lpSpec, is6581: false);
        int bypassPtr = emitter.AppendFilterBypass(tables);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "FilteredLead", Ad = 0x09, Sr = 0xA8, FtPtr = lpPtr, IsPerNoteFilter = true },
            new() { Id = 2, Name = "DryPluck", Ad = 0x06, Sr = 0x42, FtPtr = 0, IsPerNoteFilter = false },
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 64, Pitch = 60, Prog = 80, Progs = [80], IsMelodyRole = true },
            new() { Id = 2, R0 = 128, R1 = 160, Pitch = 62, Prog = 80, Progs = [80], IsMelodyRole = true },
            new() { Id = 3, R0 = 192, R1 = 256, Pitch = 64, Prog = 80, Progs = [80], IsMelodyRole = true },
        };
        var sections = new List<(int R0, int R1)> { (0, 128), (128, 176), (176, 304) };
        var req = new AutotuneRequest(
            ActiveCleanEvents: events, Instruments: instruments, Tables: tables,
            FxPtrs: new Dictionary<string, int>(), LoudnessProfileDict: new Dictionary<string, LoudnessProfileEntry>(),
            SecPerRow: 0.12, SidModel: "8580", BarRows: 16, Multispeed: 1, Brightness: 0.0,
            FilterRouting: "auto", ExtraRingmodProgs: new HashSet<int>(), PercEvents: [],
            NumSids: 1, SidModels: ["8580"], StereoStage: "spectral", Layering: false,
            MaxClustersOverride: null, CachedState: null, ReturnState: false);

        // Case 1: Dry middle section (S1) between two LP sections (S0, S2) must stay bypassed, NOT overwritten with lpPtr
        var outDry = SidFontPostOptimizer.Optimize(
            req, sections, new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 1 },
            instruments, tables, emitter, ["8580"], true, false, new Dictionary<string, LoudnessProfileEntry>());
        Assert.Equal(lpPtr, outDry.SectionFtPtrsByChip![0][0]);
        Assert.Equal(bypassPtr, outDry.SectionFtPtrsByChip[0][1]);
        Assert.Equal(lpPtr, outDry.SectionFtPtrsByChip[0][2]);

        // Case 2: Active middle section (S1) between two bypass sections (S0, S2) must keep lpPtr, NOT be overwritten by bypassPtr
        var outBypassProtect = SidFontPostOptimizer.Optimize(
            req, sections, new Dictionary<int, int> { [1] = 2, [2] = 1, [3] = 2 },
            instruments, tables, emitter, ["8580"], true, false, new Dictionary<string, LoudnessProfileEntry>());
        Assert.Equal(bypassPtr, outBypassProtect.SectionFtPtrsByChip![0][0]);
        Assert.Equal(lpPtr, outBypassProtect.SectionFtPtrsByChip[0][1]);
        Assert.Equal(bypassPtr, outBypassProtect.SectionFtPtrsByChip[0][2]);
    }

    [Fact]
    public void SidFontPostOptimizer_PartialAffinityRecomputesPartition_AndHandlesEmptyChipModels()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Bass", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
            new() { Id = 2, Name = "Flute", Ad = 0x09, Sr = 0xA8, FtPtr = 0 },
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 32, Pitch = 36, Prog = 33, Progs = [33], IsBassRole = true },
            new() { Id = 2, R0 = 0, R1 = 32, Pitch = 84, Prog = 73, Progs = [73], IsMelodyRole = true },
        };
        var req = new AutotuneRequest(
            ActiveCleanEvents: events, Instruments: instruments, Tables: tables,
            FxPtrs: new Dictionary<string, int>(), LoudnessProfileDict: new Dictionary<string, LoudnessProfileEntry>(),
            SecPerRow: 0.12, SidModel: "6581", BarRows: 16, Multispeed: 1, Brightness: 0.0,
            FilterRouting: "auto", ExtraRingmodProgs: new HashSet<int>(), PercEvents: [],
            NumSids: 2, SidModels: ["6581", "8580"], StereoStage: "spectral", Layering: false,
            MaxClustersOverride: null, CachedState: null, ReturnState: false);

        // Partial existingChipAffinity only covers prog "33", missing "73" -> must re-partition across both chips
        var partialAffinity = new Dictionary<(int SecId, string ProgKey), int> { [(0, "33")] = 0 };
        var outMulti = SidFontPostOptimizer.Optimize(
            req, [(0, 64)], new Dictionary<int, int> { [1] = 1, [2] = 2 },
            instruments, tables, emitter, ["6581", "8580"], true, false, new Dictionary<string, LoudnessProfileEntry>(),
            existingChipAffinity: partialAffinity);

        Assert.NotNull(outMulti.ChipAffinityMap);
        Assert.True(outMulti.ChipAffinityMap!.ContainsKey((0, "73")));
        Assert.NotEqual(outMulti.ChipAffinityMap[(0, "33")], outMulti.ChipAffinityMap[(0, "73")]);

        // Empty chipModels array must not throw ArgumentException
        var outEmpty = SidFontPostOptimizer.Optimize(
            req, [(0, 64)], new Dictionary<int, int> { [1] = 1, [2] = 2 },
            instruments, tables, emitter, [], true, false, new Dictionary<string, LoudnessProfileEntry>());
        Assert.NotNull(outEmpty);
    }

    [Fact]
    public void ChipPartitioner_OrchestralWithoutCc10_DistributesAcrossChips()
    {
        var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>
        {
            [0] =
            [
                new ChipPartitionTask { SecId = 0, ProgKey = "33", DominantProg = 33, RoleCh = 2, TotalActiveRows = 32, CentroidHz = 120.0, HasExplicitPan = false },
                new ChipPartitionTask { SecId = 0, ProgKey = "48", DominantProg = 48, RoleCh = 1, TotalActiveRows = 32, CentroidHz = 650.0, HasExplicitPan = false },
                new ChipPartitionTask { SecId = 0, ProgKey = "73", DominantProg = 73, RoleCh = 0, TotalActiveRows = 32, CentroidHz = 2800.0, HasExplicitPan = false },
            ]
        };

        var res = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids: 3, stereoStage: "orchestral");

        Assert.Equal(3, res.ChipAffinity.Values.Distinct().Count());
    }

    [Fact]
    public void GenomeTables_AppendFilterBypass_Respects255EntryLimit()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        for (int i = 0; i < 254; i++)
        {
            tables.FtL.Add(0x00);
            tables.FtR.Add(0x40);
        }

        // 254 existing rows -> adding 2-row bypass would exceed 255 -> must return 0
        int ptrOver = emitter.AppendFilterBypass(tables);
        Assert.Equal(0, ptrOver);
        Assert.Equal(254, tables.FtL.Count);

        // 253 existing rows -> adding 2-row bypass fits at 254..255 -> must succeed
        tables.FtL.RemoveAt(253);
        tables.FtR.RemoveAt(253);
        int ptrFit = emitter.AppendFilterBypass(tables);
        Assert.Equal(254, ptrFit);
        Assert.Equal(255, tables.FtL.Count);
    }
}
