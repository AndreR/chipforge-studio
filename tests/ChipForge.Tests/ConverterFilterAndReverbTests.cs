using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

public class ConverterFilterAndReverbTests
{
    [Fact]
    public void HasNoiseWaveform_DistinguishesNoiseFromGt2ControlEscapesAndHandlesCycles()
    {
        var tables = new SongTables();
        // Prog 1 (1-based ptr 1): real noise 0x81
        tables.WtL.AddRange([0x81, Gt2Constants.TableEndJump]);
        tables.WtR.AddRange([0x00, 0x00]);
        Assert.True(FilterMaskAndCoherencePrimitives.HasNoiseWaveform(tables, 1));

        // Prog 2 (ptr 3): GT2 escaped test/gate bytes 0xE8/0xE9 (NOT noise!)
        int p2 = tables.WtL.Count + 1;
        tables.WtL.AddRange([0xE8, 0xE9, 0x41, Gt2Constants.TableEndJump]);
        tables.WtR.AddRange([0x00, 0x00, 0x00, 0x00]);
        Assert.False(FilterMaskAndCoherencePrimitives.HasNoiseWaveform(tables, p2));

        // Prog 3 (ptr 7): 0xF7 CmdSetWave with raw noise byte 0x81
        int p3 = tables.WtL.Count + 1;
        tables.WtL.AddRange([0xF7, Gt2Constants.TableEndJump]);
        tables.WtR.AddRange([0x81, 0x00]);
        Assert.True(FilterMaskAndCoherencePrimitives.HasNoiseWaveform(tables, p3));

        // Prog 4 (ptr 9): self-looping 0xF8 jump with tonal wave only
        int p4 = tables.WtL.Count + 1;
        tables.WtL.AddRange([0x11, 0xF8]);
        tables.WtR.AddRange([0x00, (byte)p4]);
        Assert.False(FilterMaskAndCoherencePrimitives.HasNoiseWaveform(tables, p4));
    }

    [Fact]
    public void ComputeLayerFilterSensitivity_ScoresTopologiesCutoffResonanceAndNoise()
    {
        // Bypass / disabled returns 0
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(true, 0x80, 0x20, 0x0F, false));
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, 0x00, -1, 0x00, false));

        double lpOpen = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, Gt2Constants.FilterLp, 0xC0, 0, false);
        double lpNarrow = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, Gt2Constants.FilterLp, 0x08, 0, false);
        double lpHighRes = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, Gt2Constants.FilterLp, 0x08, 12, false);
        double bpTonal = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, Gt2Constants.FilterBp, 0x40, 0, false);
        double hpTonal = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, Gt2Constants.FilterHp, 0x40, 0, false);
        double bpNoise = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(true, Gt2Constants.FilterBp, 0x40, 0, false);

        // Ensure Gt2Constants.Filter* (0x90..0xF0) AND masked (0x10..0x70) produce identical scores
        double bpMasked = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(false, 0x20, 0x40, 0, false);
        Assert.Equal(bpTonal, bpMasked, precision: 6);

        Assert.True(lpNarrow > lpOpen, $"Expected narrow LP ({lpNarrow}) > open LP ({lpOpen})");
        Assert.True(lpHighRes > lpNarrow, $"Expected high-Q LP ({lpHighRes}) > zero-Q LP ({lpNarrow})");
        Assert.True(bpTonal > lpOpen, $"Expected BP ({bpTonal}) > open LP ({lpOpen})");
        Assert.True(hpTonal > lpOpen, $"Expected HP ({hpTonal}) > open LP ({lpOpen})");
        Assert.Equal(bpTonal * 1.75, bpNoise, precision: 6);
    }

    [Fact]
    public void InjectHardwareReverbEcho_ClonesTimbreFaithfullyAndClearsLayerOwnership()
    {
        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Saw Lead",
                Ad = 0x26,
                Sr = 0xA8,
                WtPtr = 5,
                PtPtr = 3,
                FtPtr = 2,
                StPtr = 1,
                VibDelay = 4,
                GateTimer = 0x02,
                FirstWave = 0x09,
                DualLayerInstId = 99,
                ExtraLayers = [new ExtraVoiceLayerSpec(99, CrossChip: true)],
                AutoVariantRule = new InstrumentVariantRule { GroupId = 1, GroupName = "test-rule" },
            },
            new()
            {
                Id = 2,
                Name = "Short Pluck",
                Ad = 0x02,
                Sr = 0x05,
                WtPtr = 9,
                GateTimer = 0x02,
                FirstWave = 0x09,
            },
        };
        var instMaxWtRel = new Dictionary<int, int> { [1] = 0, [2] = 0 };

        const int totalRows = 32;
        var chRows = Enumerable.Range(0, 3)
            .Select(_ => Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray())
            .ToArray();
        var chActiveEv = Enumerable.Range(0, 3).Select(_ => new QuantizedEvent?[totalRows]).ToArray();

        // Lead 1 at row 0
        var ev1 = new QuantizedEvent { Id = 1, R0 = 0, R1 = 4, Pitch = 64, Dyn = 0.9, Prog = 80, PrefCh = 0 };
        chRows[0][0] = new TrackerRow { Note = 0x94, Inst = 1 };
        for (int r = 0; r < 4; r++) chActiveEv[0][r] = ev1;

        // Lead 2 at row 16 (separated by > minEchoGap)
        var ev2 = new QuantizedEvent { Id = 2, R0 = 16, R1 = 20, Pitch = 67, Dyn = 0.9, Prog = 1, PrefCh = 0 };
        chRows[0][16] = new TrackerRow { Note = 0x97, Inst = 2 };
        for (int r = 16; r < 20; r++) chActiveEv[0][r] = ev2;

        // Explicit reverb=false injects nothing
        Assert.Equal(0, Stage3Fx.InjectHardwareReverbEcho(chRows, chActiveEv, totalRows, instruments, instMaxWtRel, reverb: false));
        Assert.Equal(2, instruments.Count);

        // Explicit reverb=true clones faithfully per source instrument
        int injected = Stage3Fx.InjectHardwareReverbEcho(chRows, chActiveEv, totalRows, instruments, instMaxWtRel, reverb: true);
        Assert.Equal(2, injected);
        Assert.Equal(4, instruments.Count);

        var echo1 = instruments[2];
        Assert.Equal(5, echo1.WtPtr);
        Assert.Equal(3, echo1.PtPtr);
        Assert.Equal(2, echo1.FtPtr);
        Assert.Equal(0, echo1.StPtr);
        Assert.Equal(0, echo1.VibDelay);
        Assert.Equal(0x26, echo1.Ad); // Attack=2, Decay=6 preserved
        Assert.Equal(0x47, echo1.Sr); // Sustain RoundToInt(10*0.45)=4 (banker's rounding), Release min(8,7)=7
        Assert.Equal(0, echo1.DualLayerInstId);
        Assert.Null(echo1.ExtraLayers);
        Assert.Null(echo1.AutoVariantRule);
        Assert.Equal(1, echo1.BakedFromInstId);

        var echo2 = instruments[3];
        Assert.Equal(9, echo2.WtPtr);
        Assert.Equal(0x02, echo2.Ad); // Decay=2 preserved (not collapsed to 0 / 6 ms click)
        Assert.Equal(0x05, echo2.Sr); // Sustain=0, Release=5 preserved
        Assert.Equal(2, echo2.BakedFromInstId);
    }
}
