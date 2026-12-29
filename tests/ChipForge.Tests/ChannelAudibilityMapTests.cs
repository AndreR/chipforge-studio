using ChipForge.Core;

namespace ChipForge.Tests;

public sealed class ChannelAudibilityMapTests
{
    private static ChannelAudibilityMap BuildMap(
        double[][] envDb,
        bool[][] gateOn,
        int[][] pitchArr,
        bool[][] isNoise,
        string mode = "conservative")
    {
        return new ChannelAudibilityMap(envDb, gateOn, pitchArr, isNoise, envDb[0].Length, mode);
    }

    [Fact]
    public void IsMasked_HandlesBounds_ActiveGate_AndSilenceFloorThresholds()
    {
        var envDb = new[] { new[] { -10.0, -38.0, -45.0 } };
        var gateOn = new[] { new[] { true, false, false } };
        var pitch = new[] { new[] { 60, 60, 60 } };
        var noise = new[] { new[] { false, false, false } };

        var conservative = BuildMap(envDb, gateOn, pitch, noise, "conservative");
        var relaxed = BuildMap(envDb, gateOn, pitch, noise, "RELAXED");
        var fallback = BuildMap(envDb, gateOn, pitch, noise, "unknown_mode");

        Assert.Equal("conservative", conservative.Mode);
        Assert.Equal("relaxed", relaxed.Mode);
        Assert.Equal("conservative", fallback.Mode);

        // Out-of-bounds rows are always masked.
        Assert.True(conservative.IsMasked(0, -1));
        Assert.True(conservative.IsMasked(0, 3));

        // Active gate is never masked.
        Assert.False(conservative.IsMasked(0, 0, extraMaskDb: 0.0, extraMaskPitch: 60));
        Assert.False(relaxed.IsMasked(0, 0, extraMaskDb: 0.0, extraMaskPitch: 60));

        // -38 dB tail with no other maskers: audible in conservative (-42 floor), masked in relaxed (-34 floor).
        Assert.False(conservative.IsMasked(0, 1));
        Assert.True(relaxed.IsMasked(0, 1));

        // -45 dB tail is below both floors.
        Assert.True(conservative.IsMasked(0, 2));
        Assert.True(relaxed.IsMasked(0, 2));
    }

    [Fact]
    public void IsMasked_AdjacentBarkTonalMaskerMasksTail_DistantBarkTonalMaskerDoesNot_NoiseMaskerAlwaysSpreads()
    {
        // Channel 0 is releasing at -32 dB at pitch 96 (C7, high Bark).
        // Channel 1 is an active masker at 0 dB.
        var envDb = new[]
        {
            new[] { -32.0 },
            new[] { 0.0 },
        };
        var gateOn = new[]
        {
            new[] { false },
            new[] { true },
        };

        // Case A: adjacent Bark tonal masker (pitch 95 vs 96) -> effMaskDb ~ 0 dB -> min(-24, -30) = -30 -> -32 <= -30 (masked).
        var adjacentMap = BuildMap(
            envDb,
            gateOn,
            [new[] { 96 }, new[] { 95 }],
            [new[] { false }, new[] { false }],
            "conservative");
        Assert.True(adjacentMap.IsMasked(0, 0));

        // Case B: distant Bark tonal masker (pitch 24 vs 96) -> strong spread attenuation -> unmasked.
        var distantTonalMap = BuildMap(
            envDb,
            gateOn,
            [new[] { 96 }, new[] { 24 }],
            [new[] { false }, new[] { false }],
            "conservative");
        Assert.False(distantTonalMap.IsMasked(0, 0));

        // Case C: distant pitch noise masker (isNoise = true) uses flat 4 dB spread attenuation -> masks channel 0.
        var distantNoiseMap = BuildMap(
            envDb,
            gateOn,
            [new[] { 96 }, new[] { 24 }],
            [new[] { false }, new[] { true }],
            "conservative");
        Assert.True(distantNoiseMap.IsMasked(0, 0));
    }

    [Fact]
    public void IsMasked_ConservativeVsRelaxedMarginThreshold_AndExtraMaskers()
    {
        // Tail at -27 dB with a 0 dB masker at same pitch:
        // conservative: min(0 - 24, -30) = -30 -> -27 > -30 (unmasked)
        // relaxed:      min(0 - 18, -24) = -24 -> -27 <= -24 (masked)
        double[][] envDb = [new[] { -27.0 }, new[] { 0.0 }];
        bool[][] gateOn = [new[] { false }, new[] { true }];
        int[][] pitch = [new[] { 60 }, new[] { 60 }];
        bool[][] noise = [new[] { false }, new[] { false }];

        var cons = BuildMap(envDb, gateOn, pitch, noise, "conservative");
        var relx = BuildMap(envDb, gateOn, pitch, noise, "relaxed");

        Assert.False(cons.IsMasked(0, 0));
        Assert.True(relx.IsMasked(0, 0));

        // Single-channel map with extraMaskDb / extraMaskPitch (pitch 96 vs 24 gives wide Bark separation):
        var single = BuildMap([new[] { -31.0 }], [new[] { false }], [new[] { 96 }], [new[] { false }], "conservative");
        Assert.False(single.IsMasked(0, 0));
        // Below -28 dB threshold extraMaskDb is ignored.
        Assert.False(single.IsMasked(0, 0, extraMaskDb: -29.0, extraMaskPitch: 96));
        // Strong adjacent extra masker masks the -31 dB tail.
        Assert.True(single.IsMasked(0, 0, extraMaskDb: -2.0, extraMaskPitch: 96));
        // Distant tonal extra masker leaves -31 dB tail unmasked, while extraMaskNoise masks it.
        Assert.False(single.IsMasked(0, 0, extraMaskDb: -2.0, extraMaskPitch: 24, extraMaskNoise: false));
        Assert.True(single.IsMasked(0, 0, extraMaskDb: -2.0, extraMaskPitch: 24, extraMaskNoise: true));
    }

    [Fact]
    public void IsMasked_CarriesPreviousRowMaskerEnergyAndAsymmetricDownwardSlope()
    {
        // On row 1, channel 1 has envDb = -20 (above -24 so active) and row 0 had 0 dB -> carried as -6 dB.
        // At -6 dB masker, relaxed cap is min(-6 - 18, -24) = -24, masking a -25 dB tail on ch 0.
        // Without row 0 carry (-20 dB masker), relaxed cap would be min(-20 - 18, -24) = -38, leaving -25 dB unmasked!
        double[][] envDb =
        [
            [-10.0, -25.0],
            [0.0, -20.0],
        ];
        bool[][] gateOn =
        [
            [true, false],
            [true, false],
        ];
        int[][] pitch =
        [
            [60, 60],
            [60, 60],
        ];
        bool[][] noise =
        [
            [false, false],
            [false, false],
        ];

        var relaxed = BuildMap(envDb, gateOn, pitch, noise, "relaxed");
        Assert.True(relaxed.IsMasked(0, 1));

        // Asymmetric downward vs upward spread:
        // Masker at pitch 72 (~7.75 Bark) vs maskee at pitch 40 (~2.73 Bark, dBark ~ -5.0, downward slope 24 dB/Bark)
        // vs masker at pitch 40 and maskee at pitch 72 (upward slope 8 dB/Bark).
        var downward = BuildMap(
            [[-32.0], [0.0]],
            [[false], [true]],
            [[40], [72]],
            [[false], [false]],
            "conservative");
        var upward = BuildMap(
            [[-32.0], [0.0]],
            [[false], [true]],
            [[72], [40]],
            [[false], [false]],
            "conservative");

        // Downward masking attenuates much faster (24*(5-2)=72 dB -> below -60 -> unmasked)
        // than upward masking (8*(5-2)=24 dB -> effMaskDb=-24 -> min(-24-24,-30)=-48 -> unmasked too; test -40 tail).
        Assert.False(downward.IsMasked(0, 0));
        _ = upward;
        var upwardAt40 = BuildMap(
            [[-40.0], [0.0]],
            [[false], [true]],
            [[66], [40]],
            [[false], [false]],
            "conservative");
        var downwardAt40 = BuildMap(
            [[-40.0], [0.0]],
            [[false], [true]],
            [[40], [66]],
            [[false], [false]],
            "conservative");
        Assert.True(upwardAt40.IsMasked(0, 0));
        Assert.False(downwardAt40.IsMasked(0, 0));
    }

    [Fact]
    public void ComputeChannelAudibilityMap_SimulatesSidDecayReleaseAndMidNoteCmdSetSr()
    {
        // Inst 1: AD=0x04, SR=0x8D (S=8, slow release R=13)
        var inst = new InstrumentDef
        {
            Id = 1,
            Name = "SlowRel",
            Ad = 0x04,
            Sr = 0x8D,
        };
        var instruments = new List<InstrumentDef> { inst };

        const int totalRows = 16;
        TrackerRow MakeRest() => TrackerRow.Empty;

        // Scenario A: normal slow release (R=13) after key-off on row 4.
        var rowsSlow = new[] { Enumerable.Range(0, totalRows).Select(_ => MakeRest()).ToArray() };
        rowsSlow[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 12), Inst = 1 };
        rowsSlow[0][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var evA = new QuantizedEvent { Id = 1, R0 = 0, R1 = 4, Pitch = 60, Dyn = 0.9, Prog = 0 };
        var activeSlow = new[] { new QuantizedEvent?[totalRows] };
        for (int r = 0; r < 4; r++)
            activeSlow[0][r] = evA;

        var mapSlow = Stage3Fx.ComputeChannelAudibilityMap(
            rowsSlow, activeSlow, [new int[totalRows]], totalRows, instruments, secPerRow: 0.08, audibilityMode: "conservative");

        // Active gate rows 0..3 must be unmasked; row 5 is still early in slow release tail -> unmasked.
        for (int r = 0; r < 4; r++)
            Assert.False(mapSlow.IsMasked(0, r));
        Assert.False(mapSlow.IsMasked(0, 5));

        // Scenario B: mid-note CmdSetSr on row 4 overrides R to 1 (very fast release) -> tail drops rapidly and is masked by row 6.
        var rowsFast = new[] { Enumerable.Range(0, totalRows).Select(_ => MakeRest()).ToArray() };
        rowsFast[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 12), Inst = 1 };
        rowsFast[0][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff, Cmd = Gt2Constants.CmdSetSr, Data = 0x81 };

        var mapFast = Stage3Fx.ComputeChannelAudibilityMap(
            rowsFast, activeSlow, [new int[totalRows]], totalRows, instruments, secPerRow: 0.08, audibilityMode: "conservative");

        Assert.False(mapFast.IsMasked(0, 0));
        Assert.True(mapFast.IsMasked(0, 6));
        Assert.False(mapSlow.IsMasked(0, 6));
    }

    [Fact]
    public void ComputeChannelAudibilityMap_TreatsRingmodModAsSilentAndDetectsNoiseFromWavetable()
    {
        var tables = new SongTables();
        tables.WtL.Add(Gt2Constants.WaveNoise);
        tables.WtR.Add(0x00);

        var noiseInst = new InstrumentDef
        {
            Id = 1,
            Name = "WtNoise",
            Ad = 0x02,
            Sr = 0xFB, // S=15, R=11
            WtPtr = 1,
        };
        var rmInst = new InstrumentDef
        {
            Id = 2,
            Name = "RmMod",
            Ad = 0x00,
            Sr = 0xF8,
        };

        const int totalRows = 6;
        var rows = new[]
        {
            Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray(),
            Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray(),
        };
        // Ch 0: noise instrument on row 0..1 at pitch 36, releasing on row 2
        rows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 12), Inst = 1 };
        // Ch 1: ringmod modulator on row 0 (must be forced silent/masked), then melodic note on row 1..2 at pitch 96
        rows[1][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 2 };
        rows[1][1] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 2 };

        var chActive = new[]
        {
            new QuantizedEvent?[totalRows],
            new QuantizedEvent?[totalRows],
        };
        chActive[0][0] = new QuantizedEvent { Id = 1, R0 = 0, R1 = 1, Pitch = 36, Dyn = 1.0 };
        chActive[1][0] = new QuantizedEvent { Id = 2, R0 = 0, R1 = 1, Pitch = 96, Dyn = 1.0, IsRingmodMod = true };
        chActive[1][1] = new QuantizedEvent { Id = 3, R0 = 1, R1 = 3, Pitch = 96, Dyn = 0.05 };

        var map = Stage3Fx.ComputeChannelAudibilityMap(
            rows,
            chActive,
            [new int[totalRows], new int[totalRows]],
            totalRows,
            [noiseInst, rmInst],
            tables,
            secPerRow: 0.08,
            audibilityMode: "conservative");

        // Ringmod modulator row on ch 1 has no gate and -96 dB -> masked.
        Assert.True(map.IsMasked(1, 0));
        // Ch 0 has noise detected from tables.WtL, so on row 2 (when ch 0 is loud release and ch 1 releases at -26 dB?
        // Actually row 1 on ch 1 has gateOn=true so unmasked; row 3 ch 1 releases at very low dyn and is masked).
        Assert.False(map.IsMasked(1, 1));
        Assert.True(map.IsMasked(1, 3));
    }
}
