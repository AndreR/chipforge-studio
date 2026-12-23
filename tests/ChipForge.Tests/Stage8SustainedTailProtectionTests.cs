using System;
using System.Collections.Generic;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class Stage8SustainedTailProtectionTests
{
    private static unsafe SidFontTier MakeSimpleTier(
        string kind,
        byte ad,
        byte sr,
        float loss,
        byte wave = 0x21,
        Dictionary<string, float>? crossEval = null,
        params (byte W, byte N)[] extraWt)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            FirstWave = 0xFF,
            GateTimer = 0x02,
            PtInit = 0x0800,
        };
        g.WtWave[0] = wave;
        g.WtNote[0] = 0x00;
        int len = 1;
        for (int i = 0; i < extraWt.Length && len < 16; i++)
        {
            g.WtWave[len] = extraWt[i].W;
            g.WtNote[len] = extraWt[i].N;
            len++;
        }
        g.WtLen = (byte)len;

        return new SidFontTier
        {
            Kind = kind,
            Voices = kind == SidFontTierKinds.CrossSid2v ? 2 : 1,
            Chips = ["8580"],
            Loss = loss,
            CrossEvalMatrix = crossEval,
            Layers =
            [
                new SidFontLayer
                {
                    Chip = "8580",
                    LayerVol = 15,
                    Genome = SidFontGenomeData.FromNative(in g),
                }
            ],
        };
    }

    [Fact]
    public void EstimateSidDecayDropDb_MatchesMos6581_8580Physics_AndHonorsWtOverrides()
    {
        // D=10 (1.500 s), S=0, A=1 (8 ms): after 0.85 s ~ -23.6 dB; S=7 (level 119): ~ -6.6 dB
        double dropDead = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(baseA: 1, baseD: 10, baseS: 0, durationSec: 0.85);
        double dropSust = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(baseA: 0, baseD: 12, baseS: 7, durationSec: 0.85);
        Assert.InRange(dropDead, 22.0, 25.0);
        Assert.InRange(dropSust, 6.0, 7.0);

        // Slow attack A=11 (800 ms) has not entered decay phase at 0.50 s
        double dropSlowAtt = FilterMaskAndCoherencePrimitives.EstimateSidDecayDropDb(baseA: 11, baseD: 0, baseS: 0, durationSec: 0.50);
        Assert.Equal(0.0, dropSlowAtt, precision: 6);

        // WT SETAD (0xF5) / SETSR (0xF6) override to S=7 must prevent false collapse detection
        var wtSustTier = MakeSimpleTier(SidFontTierKinds.Dry1v, ad: 0x1A, sr: 0x02, loss: 0.45f, wave: 0x21, crossEval: null, (0xF5, 0x0C), (0xF6, 0x73));
        var (maxS, minDrop) = FilterMaskAndCoherencePrimitives.EvaluateTierSustainProfile(wtSustTier, durationSec: 0.85);
        Assert.Equal(7, maxS);
        Assert.InRange(minDrop, 6.0, 7.0);
    }

    [Fact]
    public void ShouldPreserveSustainedRawCell_ProtectsCompatibleLongNotes_AndRejectsRegisterOrTimbreJumps()
    {
        var midShortCell = new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger" };
        var midLongCell = new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger" };
        var highLongCell = new SidFontCell { Register = "high", Duration = "long", VelocityBand = "mid", Articulation = "retrigger" };

        var shortDead = MakeSimpleTier(SidFontTierKinds.Dry1v, ad: 0x1A, sr: 0x02, loss: 0.45f, wave: 0x21);
        var longSust = MakeSimpleTier(SidFontTierKinds.Dry1v, ad: 0x0C, sr: 0x73, loss: 0.83f, wave: 0x21);
        var longSustTri = MakeSimpleTier(SidFontTierKinds.Dry1v, ad: 0x0C, sr: 0x73, loss: 0.83f, wave: 0x11);

        // Compatible same-register, same-waveform long 0.85 s note -> preserve sustained cell
        Assert.True(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midShortCell, shortDead, midLongCell, longSust, durationSec: 0.85));

        // Cross-register jump (mid -> high) must be rejected even with identical waveform
        Assert.False(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midShortCell, shortDead, highLongCell, longSust, durationSec: 0.85));

        // Orthogonal waveform family jump (Sawtooth 0x21 -> Triangle 0x11) must be rejected
        Assert.False(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midShortCell, shortDead, midLongCell, longSustTri, durationSec: 0.85));

        // Severe filter cutoff+resonance jump (cut=11,res=3 -> cut=39,res=12, matching Lead 8 M8) must be rejected
        var gShortF = shortDead.Layers[0].ResolveGenome();
        var gLongF = longSust.Layers[0].ResolveGenome();
        var fShort = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 11, FiltRes = 3, FiltVoiceMask = 7 };
        var fLongBright = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 39, FiltRes = 12, FiltVoiceMask = 7 };
        var filtShort = new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], Loss = 0.45f, Layers = [SidFontLayer.FromNative(in gShortF, in fShort, "8580")] };
        var filtLongBright = new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], Loss = 0.83f, Layers = [SidFontLayer.FromNative(in gLongF, in fLongBright, "8580")] };
        // Same-register severe filter cutoff+resonance jump (cut=11,res=3 -> cut=39,res=12) must be rejected
        Assert.False(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midShortCell, filtShort, midLongCell, filtLongBright, durationSec: 0.85));
        Assert.True(FilterMaskAndCoherencePrimitives.ComputePatchTimbreDistance(filtShort, filtLongBright) > 0.45);

        // Short 0.14 s note: drop delta stays well under 6 dB -> keep unified cell
        Assert.False(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midShortCell, shortDead, midLongCell, longSust, durationSec: 0.14));

        // Never switch when raw cell does not have higher sustain
        Assert.False(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midLongCell, longSust, midShortCell, shortDead, durationSec: 0.85));

        // Multi-layer chosen tier with a sustaining second layer must NOT trigger override
        var multiSust = new SidFontTier
        {
            Kind = SidFontTierKinds.CrossSid2v,
            Voices = 2,
            Chips = ["8580", "8580"],
            Loss = 0.25f,
            Layers = [shortDead.Layers[0], longSust.Layers[0]],
        };
        Assert.False(FilterMaskAndCoherencePrimitives.ShouldPreserveSustainedRawCell(midShortCell, multiSust, midLongCell, longSust, durationSec: 0.85));
    }

    [Fact]
    public void SidFontAutotuneHook_PreservesSustainedMidLongCell_InsideShortDominatedPhrase()
    {
        // Reproduces a Lead 8 (GM 87) phrase structure: many short notes (S=0 winner)
        // plus one 0.85 s long note whose own cell is mid/long (S=7) with CrossEvalMatrix from old loss.
        var shortTier = MakeSimpleTier(
            SidFontTierKinds.Dry1v,
            ad: 0x1A,
            sr: 0x02,
            loss: 0.45f,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 0.45f,
                ["mid/long/mid/retrigger"] = 1.62f,
            });
        var longTier = MakeSimpleTier(
            SidFontTierKinds.Dry1v,
            ad: 0x0C,
            sr: 0x73,
            loss: 0.83f,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 1.23f,
                ["mid/long/mid/retrigger"] = 0.83f,
            });

        var entry = new SidFontEntry
        {
            Id = "gm:087",
            Name = "Lead 8 (bass + lead)",
            Category = SidFontCategories.ForGmProgram(87),
            GmProgram = 87,
            RegisterAnchors = [38, 65, 92],
            Cells =
            [
                new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [shortTier] },
                new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [longTier] },
            ],
        };

        var stack = new SidFontStack(
        [
            new SidFontFile
            {
                Manifest = new SidFontManifest { Id = "test_s8", Name = "Stage 8 Test", Multispeed = 4, PrimaryChip = "8580" },
                Bank = new SidFontBank { Entries = [entry] },
            }
        ]);

        // 16 short notes (0.14 s = 2 rows at 0.07 s/row) + 1 long note (0.84 s = 12 rows) in the same phrase
        const double secPerRow = 0.07;
        var events = new List<QuantizedEvent>();
        int id = 1;
        for (int i = 0; i < 16; i++)
        {
            int r0 = i * 2;
            events.Add(new QuantizedEvent { Id = id++, R0 = r0, R1 = r0 + 2, Pitch = 65, Vel = 100, Cc7 = 100, Cc11 = 127, Dyn = 0.8, Prog = 87, Progs = [87], Trk = 4 });
        }
        int longEventId = id;
        events.Add(new QuantizedEvent { Id = longEventId, R0 = 32, R1 = 44, Pitch = 65, Vel = 100, Cc7 = 100, Cc11 = 127, Dyn = 0.8, Prog = 87, Progs = [87], Trk = 4 });

        var buildRes = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var req = new AutotuneRequest(
            events, buildRes.Instruments, buildRes.Tables, buildRes.FxPtrs,
            new Dictionary<string, LoudnessProfileEntry>(), secPerRow, "8580", 16, 1, 0.0, "auto",
            new HashSet<int>(), [], 1, ["8580"], "orchestral", false, 4, null, false);

        var hook = new SidFontAutotuneHook(stack);
        var res = hook.AutotuneSongInstruments(req);

        Assert.NotNull(res.EventInstMap);
        Assert.True(res.EventInstMap.TryGetValue(1, out int shortInstId));
        Assert.True(res.EventInstMap.TryGetValue(longEventId, out int longInstId));

        var shortInst = buildRes.Instruments[shortInstId - 1];
        var longInst = buildRes.Instruments[longInstId - 1];

        Assert.Equal("mid/short/mid/retrigger", shortInst.SidFontCellKey);
        Assert.Equal(0, shortInst.BaseS);
        Assert.Equal("mid/long/mid/retrigger", longInst.SidFontCellKey);
        Assert.Equal(7, longInst.BaseS);
    }

    [Fact]
    public void FilterSovereignty_PreservesCompatibleFilterMaskBit_ForInactiveVoiceInReleaseTail()
    {
        // Reproduces M8b r=248 (17.32 s): ch0 (LP cut=16, res=0, R=3) enters release tail while
        // ch1 triggers a compatible LP (cut=11, res=3). Both share the chip filter without unfiltering
        // ch0's release tail (maxResDelta=3 matches ArrangementTrellisOptimizer).
        var tables = new SongTables();
        int AppendStaticLp(byte res, byte cut)
        {
            int fp = tables.FtL.Count + 1;
            tables.FtL.Add(Gt2Constants.FilterLp);
            tables.FtR.Add((byte)((res << 4) | 0x07));
            tables.FtL.Add(0x00);
            tables.FtR.Add(cut);
            tables.AppendFtJump(0);
            return fp;
        }

        // 8580 exact reSID-fp cutoffs: cut=14 (636 Hz) vs cut=11 (504 Hz) = 0.336 oct (<= 0.35 oct).
        int fpCh0 = AppendStaticLp(res: 0, cut: 14);
        int fpCh1 = AppendStaticLp(res: 3, cut: 11);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "LeadLong", Ad = 0x0C, Sr = 0x73, FtPtr = fpCh0, IsPerNoteFilter = true, IsAutotunedMelodic = true },
            new() { Id = 2, Name = "LeadLongDry", Ad = 0x0C, Sr = 0x73, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true },
            new() { Id = 3, Name = "LeadShort", Ad = 0x1A, Sr = 0x02, FtPtr = fpCh1, IsPerNoteFilter = true, IsAutotunedMelodic = true },
            new() { Id = 4, Name = "LeadShortDry", Ad = 0x1A, Sr = 0x02, FtPtr = 0, IsAutotunedMelodic = true, IsExplicitlyDryLayer = true },
        };

        const int totalRows = 16;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
        }

        var ev0 = new QuantizedEvent { Id = 1, Trk = 0, Pitch = 72, R0 = 0, R1 = 4 };
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        for (int r = 0; r < 4; r++) chActiveEv[0][r] = ev0;
        chRows[0][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var ev1 = new QuantizedEvent { Id = 2, Trk = 0, Pitch = 75, R0 = 4, R1 = 8 };
        chRows[1][4] = new TrackerRow { Note = 0x73, Inst = 3 };
        for (int r = 4; r < 8; r++) chActiveEv[1][r] = ev1;
        chRows[1][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var origInstFp = new Dictionary<int, int> { [1] = fpCh0, [3] = fpCh1 };
        var dryFallbacks = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [1] = new(2, 0.50),
            [3] = new(4, 0.45),
        };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, dryTwinFallbacks: dryFallbacks);

        // Neither voice should be flipped to DryTwin when LP filters differ only by cut=14/res=0 vs cut=11/res=3 (0.336 oct <= 0.35 oct on 8580).
        Assert.Equal((byte)1, chRows[0][0].Inst);
        Assert.Equal((byte)3, chRows[1][4].Inst);
        // Active filter at row 4 must keep bit 0 (ch0 release tail) enabled alongside bit 1 (ch1).
        int activeFpAt4 = instruments[chRows[1][4].Inst - 1].FtPtr;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][4].Cmd == Gt2Constants.CmdSetFilterPtr && chRows[c][4].Data > 0)
                activeFpAt4 = chRows[c][4].Data;
        }
        Assert.True(activeFpAt4 >= 1 && activeFpAt4 <= tables.FtR.Count);
        Assert.Equal(0x03, tables.FtR[activeFpAt4 - 1] & 0x03);
    }

    [Fact]
    public void SidFontAutotuneHook_UnisonMergedProgKeysResolvingToSameEntry_StayInOneViterbiGroup()
    {
        // Reproduces M8d r=0/16/64/80/128/192: unison events carrying Progs=[48,87] alongside Progs=[87]
        // both resolve to gm:087 and must stay in one phrase Viterbi group rather than splitting onto mid/short.
        var shortTier = MakeSimpleTier(
            SidFontTierKinds.Dry1v, ad: 0x1A, sr: 0x02, loss: 0.57f, wave: 0x11,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 0.57f,
                ["mid/long/mid/retrigger"] = 2.69f,
            });
        var longTier = MakeSimpleTier(
            SidFontTierKinds.Dry1v, ad: 0x0C, sr: 0x73, loss: 1.02f, wave: 0x21,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 1.23f,
                ["mid/long/mid/retrigger"] = 1.02f,
            });
        var entry = new SidFontEntry
        {
            Id = "gm:087",
            Name = "Lead 8 (bass + lead)",
            Category = SidFontCategories.ForGmProgram(87),
            GmProgram = 87,
            RegisterAnchors = [38, 65, 92],
            Cells =
            [
                new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [shortTier] },
                new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [longTier] },
            ],
        };
        var stack = new SidFontStack(
        [
            new SidFontFile
            {
                Manifest = new SidFontManifest { Id = "test_s8_unison", Name = "Stage 8 Unison Test", Multispeed = 4, PrimaryChip = "8580" },
                Bank = new SidFontBank { Entries = [entry] },
            }
        ]);

        const double secPerRow = 0.07;
        var events = new List<QuantizedEvent>
        {
            // One short unison event carrying merged Progs=[48,87] (Prog=87 -> resolves to gm:087)
            new() { Id = 1, R0 = 0, R1 = 4, Pitch = 72, Vel = 100, Cc7 = 100, Cc11 = 127, Dyn = 0.8, Prog = 87, Progs = [48, 87], Trk = 3 },
            // Long note carrying Progs=[87] (same track, same gm:087 entry) in the same phrase
            new() { Id = 2, R0 = 4, R1 = 16, Pitch = 72, Vel = 100, Cc7 = 100, Cc11 = 127, Dyn = 0.8, Prog = 87, Progs = [87], Trk = 3 },
            new() { Id = 3, R0 = 16, R1 = 28, Pitch = 75, Vel = 100, Cc7 = 100, Cc11 = 127, Dyn = 0.8, Prog = 87, Progs = [87], Trk = 3 },
        };

        var buildRes = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var req = new AutotuneRequest(
            events, buildRes.Instruments, buildRes.Tables, buildRes.FxPtrs,
            new Dictionary<string, LoudnessProfileEntry>(), secPerRow, "8580", 16, 1, 0.0, "auto",
            new HashSet<int>(), [], 1, ["8580"], "orchestral", false, 4, null, false);

        var res = new SidFontAutotuneHook(stack).AutotuneSongInstruments(req);
        Assert.NotNull(res.EventInstMap);
        int idUnison = res.EventInstMap[1];
        int idLong = res.EventInstMap[2];
        Assert.Equal(buildRes.Instruments[idLong - 1].SidFontCellKey, buildRes.Instruments[idUnison - 1].SidFontCellKey);
        Assert.Equal("mid/long/mid/retrigger", buildRes.Instruments[idUnison - 1].SidFontCellKey);
    }

    [Fact]
    public void SidFontPostOptimizer_UnisonMergedProgs_StayOnWinningProgramChipAffinity()
    {
        // Reproduces M8f r=248/1272: Lead 8 (Prog=87, Trk=3) colliding on pitch G4 with Guitar (26) and
        // Strings (48) carries Progs=[26,48,87]. ChipAffinityMap must key by winning Prog ("87") so that
        // the dyad note is never exiled to SID 1 (unfiltered dry sawtooth) while its partner stays on SID 2.
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 16, Pitch = 43, Prog = 33, Progs = [33], IsBassRole = true, Dyn = 0.7 },
            new() { Id = 2, Trk = 2, R0 = 0, R1 = 16, Pitch = 59, Prog = 26, Progs = [26], Dyn = 0.4 },
            new() { Id = 3, Trk = 1, R0 = 0, R1 = 16, Pitch = 55, Prog = 48, Progs = [48], Dyn = 0.4 },
            new() { Id = 4, Trk = 3, R0 = 0, R1 = 8, Pitch = 71, Prog = 87, Progs = [87], IsMelodyRole = true, Dyn = 0.6 },
            new() { Id = 5, Trk = 3, R0 = 8, R1 = 16, Pitch = 67, Prog = 87, Progs = [26, 48, 87], IsMelodyRole = true, Dyn = 0.65 },
            new() { Id = 6, Trk = 4, R0 = 0, R1 = 16, Pitch = 81, Prog = 79, Progs = [79], Dyn = 0.5 },
        };
        var req = new AutotuneRequest(
            events, [], tables, new Dictionary<string, int>(), new Dictionary<string, LoudnessProfileEntry>(),
            0.07, "8580", 16, 4, 0.0, "auto", new HashSet<int>(), [], 3, ["8580", "8580", "8580"],
            "spectral", true, null, null, false);

        var outOpt = SidFontPostOptimizer.Optimize(
            req, [(0, 32)], new Dictionary<int, int>(), [], tables, emitter,
            ["8580", "8580", "8580"], true, false, new Dictionary<string, LoudnessProfileEntry>());

        Assert.NotNull(outOpt.ChipAffinityMap);
        Assert.Equal("87", SidFontPostOptimizer.BuildProgKey(events[4]));
        Assert.Equal("87", SidFontPostOptimizer.BuildProgKey(new QuantizedEvent { Trk = 3, Prog = 87, Progs = [] }));
        Assert.False(outOpt.ChipAffinityMap!.ContainsKey((0, "26,48,87")));
        Assert.True(outOpt.ChipAffinityMap.ContainsKey((0, "87")));
    }

    [Fact]
    public unsafe void ResolveEffectiveAdsr_FollowsF8JumpsAndStopsAtFF()
    {
        var g = new NativeSidGenome { Ad = 0x1A, Sr = 0x02, WtLen = 5 };
        g.WtWave[0] = 0xF8; g.WtNote[0] = 3;   // Jump to 1-based row 3 (index 2)
        g.WtWave[1] = 0xF6; g.WtNote[1] = 0x11; // Skipped by jump
        g.WtWave[2] = 0xF6; g.WtNote[2] = 0x73; // Executed: sustain = 7, release = 3
        g.WtWave[3] = 0xFF; g.WtNote[3] = 0;    // End of wavetable
        g.WtWave[4] = 0xF6; g.WtNote[4] = 0x00; // Unreachable after 0xFF

        var (adG, srG) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(in g);
        Assert.Equal((byte)0x1A, adG);
        Assert.Equal((byte)0x73, srG);

        var tables = new SongTables();
        tables.WtL.Add(0xF8); tables.WtR.Add(3); tables.WtJumpTargets[1] = 3;
        tables.WtL.Add(0xF6); tables.WtR.Add(0x11);
        tables.WtL.Add(0xF6); tables.WtR.Add(0x95);
        tables.WtL.Add(0xFF); tables.WtR.Add(0); tables.WtJumpTargets[4] = 0;
        tables.WtL.Add(0xF6); tables.WtR.Add(0x00);
        var ins = new InstrumentDef { Id = 1, Ad = 0x0C, Sr = 0x02, WtPtr = 1 };
        var (adI, srI) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(ins, tables);
        Assert.Equal((byte)0x0C, adI);
        Assert.Equal((byte)0x95, srI);
    }

    [Fact]
    public void SidFontPostOptimizer_AdjacentQuietSpans_DoNotSpikeMasterVolToFullScale()
    {
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 32, Pitch = 60, Prog = 48, Progs = [48], Dyn = 0.5 },
            new() { Id = 2, Trk = 1, R0 = 32, R1 = 64, Pitch = 64, Prog = 50, Progs = [50], Dyn = 0.5 },
            new() { Id = 3, Trk = 2, R0 = 64, R1 = 80, Pitch = 67, Prog = 80, Progs = [80], Dyn = 0.9 },
        };
        var trackChip = new Dictionary<int, int> { [0] = 0, [1] = 0, [2] = 0 };
        var minExcess = new Dictionary<int, double> { [1] = 10.0, [2] = 14.0 };
        var achieved = new Dictionary<int, double> { [1] = 2.0, [2] = 2.0 };
        var mvOut = new Dictionary<(int ChipIdx, int Row), byte>();

        SidFontPostOptimizer.ApplyQuietChipResidualMasterVol(
            events,
            percEvents: null,
            chipModels: ["8580"],
            new Dictionary<int, int> { [1] = 1, [2] = 2 },
            instToChip: null,
            chipAffinity: null,
            resolveSectionId: _ => 0,
            buildProgKey: null,
            trackChip,
            minExcess,
            achieved,
            resolveBaseMasterVolAtRow: (_, _) => 15,
            barRows: 16,
            mvOut);

        // Must drop at row 0 and transition smoothly at row 32 WITHOUT spiking back to 15 in between.
        Assert.True(mvOut.TryGetValue((0, 0), out byte mv0) && mv0 < 15);
        Assert.True(mvOut.TryGetValue((0, 32), out byte mv32) && mv32 < mv0);
        // Restore only at row 64 when loud note starts.
        Assert.Equal((byte)15, mvOut[(0, 64)]);
    }

    [Fact]
    public void SidFontPostOptimizer_NonAdjacentQuietSpans_RestoresMasterVolAtGapAndAnchorsNextAtOnset()
    {
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 32, Pitch = 60, Prog = 48, Progs = [48], Dyn = 0.5 },
            new() { Id = 2, Trk = 1, R0 = 32, R1 = 48, Pitch = 67, Prog = 80, Progs = [80], Dyn = 0.9 },
            new() { Id = 3, Trk = 0, R0 = 48, R1 = 80, Pitch = 62, Prog = 48, Progs = [48], Dyn = 0.5 },
            new() { Id = 4, Trk = 1, R0 = 80, R1 = 96, Pitch = 67, Prog = 80, Progs = [80], Dyn = 0.9 },
        };
        var trackChip = new Dictionary<int, int> { [0] = 0, [1] = 0 };
        var minExcess = new Dictionary<int, double> { [1] = 10.0 };
        var achieved = new Dictionary<int, double> { [1] = 2.0 };
        var mvOut = new Dictionary<(int ChipIdx, int Row), byte>();

        SidFontPostOptimizer.ApplyQuietChipResidualMasterVol(
            events,
            percEvents: null,
            chipModels: ["8580"],
            new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 1, [4] = 2 },
            instToChip: null,
            chipAffinity: null,
            resolveSectionId: _ => 0,
            buildProgKey: null,
            trackChip,
            minExcess,
            achieved,
            resolveBaseMasterVolAtRow: (_, _) => 15,
            barRows: 16,
            mvOut);

        Assert.True(mvOut.TryGetValue((0, 0), out byte mv0) && mv0 < 15);
        Assert.Equal((byte)15, mvOut[(0, 32)]);
        Assert.True(mvOut.TryGetValue((0, 48), out byte mv48) && mv48 < 15);
        Assert.Equal((byte)15, mvOut[(0, 80)]);
    }

    [Fact]
    public void SyncSid3TempoRows_RespectsByteMaxUsedInstrumentLimit()
    {
        const int totalRows = 64;
        var tables = new SongTables();
        var instruments = new List<InstrumentDef>();
        for (int i = 1; i <= 255; i++)
            instruments.Add(new InstrumentDef { Id = i, Name = $"I{i}", Ad = 0x0A, Sr = 0xC8 });

        var chRows = new TrackerRow[9][];
        for (int c = 0; c < 9; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }

        // Core allows up to byte.MaxValue (255) instruments; the GT2 63-slot limit is enforced only at .sng export.
        // Mark all 255 distinct instruments (1..255) as actively used so no 256th may be baked.
        for (int i = 0; i < 255; i++)
        {
            int c = i % 6;
            int r = i / 6;
            chRows[c][r].Note = Gt2Constants.NoteMin + 12;
            chRows[c][r].Inst = (byte)(i + 1);
        }
        chRows[0][0].Cmd = Gt2Constants.CmdSetTempo;
        chRows[0][0].Data = 0x06;
        chRows[6][0].Note = Gt2Constants.NoteMin + 24;
        chRows[6][0].Inst = 1;
        chRows[6][0].Cmd = Gt2Constants.CmdSetSr;
        chRows[6][0].Data = 0x95;

        int countBefore = instruments.Count;
        ChannelAllocator.SyncSid3TempoRows(chRows, totalRows, instruments, tables);
        Assert.Equal(countBefore, instruments.Count);
        Assert.Equal((byte)1, chRows[6][0].Inst);
    }

    [Fact]
    public void Expression_CompactEvenBarsMultirate_HalvesEmptyOddRowsAndDetuneSpeed()
    {
        const int totalRows = 32;
        var tables = new SongTables();
        tables.StL.Add(0x00);
        tables.StR.Add(0x08); // STBL ptr 1 -> low-byte detune speed 8

        var chRows = new List<List<TrackerRow>>();
        for (int c = 0; c < 3; c++)
        {
            var col = new List<TrackerRow>(totalRows);
            for (int r = 0; r < totalRows; r++)
                col.Add(new TrackerRow { Note = Gt2Constants.NoteRest });
            chRows.Add(col);
        }
        chRows[0][0] = new TrackerRow { Note = Gt2Constants.NoteMin + 24, Inst = 1, Cmd = 0x0F, Data = 0x06 };
        chRows[1][0] = new TrackerRow { Note = Gt2Constants.NoteMin + 36, Inst = 2, Cmd = 0x01, Data = 0x01 };
        // Occupied row 2 (becomes odd row 1 after pass 1) prevents a second halving pass (32 -> 16 only).
        chRows[2][2] = new TrackerRow { Note = Gt2Constants.NoteMin + 12, Inst = 1 };
        chRows[2][18] = new TrackerRow { Note = Gt2Constants.NoteMin + 12, Inst = 1 };

        var (compacted, newTotal, compactedBars) = Expression.CompactEvenBarsMultirate(
            chRows, totalRows, barRows: 16, tables: tables, multispeed: 1);

        Assert.Equal(16, newTotal);
        Assert.Equal(2, compactedBars);
        Assert.Equal((byte)0x0F, compacted[0][0].Cmd);
        Assert.Equal((byte)0x0C, compacted[0][0].Data); // doubled tempo 6 -> 12
        byte halvedPtr = compacted[1][0].Data;
        Assert.InRange(halvedPtr, (byte)1, (byte)tables.StR.Count);
        Assert.Equal((byte)0x00, tables.StL[halvedPtr - 1]);
        Assert.Equal((byte)0x04, tables.StR[halvedPtr - 1]); // halved detune 8 -> 4
    }

    [Fact]
    public void ChannelAllocator_ApplyMidiPitchBends_UsesFoldedTrackerNoteBaseFrequency()
    {
        // High WT relative offset (+24) forces MidiPitchToGt(84, 24) to fold down one octave (84 -> 72).
        var leadInst = new InstrumentDef
        {
            Id = 1,
            Name = "HighWtLead",
            Ad = 0x09,
            Sr = 0xC8,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedMelodic = true,
            BaseProg = 80,
        };
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x21, 0x18), (Gt2Constants.TableEndJump, 0x01)], // +24 semitones relative
        };

        var curve = new List<PitchBendRowPoint>
        {
            new(0.0, 0.0),
            new(4.0, 2.0),
        };
        var events = new List<QuantizedEvent>
        {
            new()
            {
                Id = 1, R0 = 0, R1 = 4, Pitch = 84, Vel = 127, Dyn = 1.0,
                Prog = 80, Progs = [80], Trk = 0, Prio = 10, PrefCh = 0, LockCh = 0, ForcedInst = 1,
                PbCurve = curve,
            },
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 8, secPerRow: 0.12, barRows: 8, multispeed: 1,
            numSids: 1, preseededInstruments: [leadInst], preseededWavetables: wt, allowClassicFallback: false);

        var row0 = alloc.ChRows[0][0];
        Assert.Equal(Gt2Constants.CmdPortaUp, row0.Cmd);
        int stPtr = row0.Data;
        Assert.InRange(stPtr, 1, alloc.Tables.StL.Count);
        int emittedSpd = (alloc.Tables.StL[stPtr - 1] << 8) | alloc.Tables.StR[stPtr - 1];

        // Compute expected speed from the actual emitted tracker note vs unfolded MIDI pitch 84.
        int emittedMidiPitch = row0.Note - Gt2Constants.NoteMin + Gt2Constants.MidiNoteOffset;
        Assert.True(emittedMidiPitch < 84, $"Expected WT octave fold below 84, got {emittedMidiPitch}.");
        double effTicksPerRow = Math.Max(1.0, 0.12 * GmPrograms.PalFps * 1.0);
        static double Freq(double p) => 440.0 * Math.Pow(2.0, (p - 69.0) / 12.0) * (16777216.0 / 985248.0);
        double expectedFolded = (Freq(emittedMidiPitch + 0.5) - Freq(emittedMidiPitch)) / effTicksPerRow;
        double wrongUnfolded = (Freq(84.5) - Freq(84.0)) / effTicksPerRow;

        Assert.True(
            Math.Abs(emittedSpd - expectedFolded) < Math.Abs(emittedSpd - wrongUnfolded),
            $"Expected bend speed near folded {expectedFolded:F1} instead of unfolded {wrongUnfolded:F1}, got {emittedSpd}.");
    }

    [Fact]
    public void ComputePostBuildDirtyEntries_TracksReplacedAndIncompleteEntries_AndShowsInPlaceLimit()
    {
        static SidFontTier MakeCompleteTier(float loss = 0.5f) => new()
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Loss = loss,
            Layers = [new SidFontLayer { Chip = "8580", GenomeHex = "00" }],
            CrossEvalMatrix = new Dictionary<string, float> { ["mid/long/mid/retrigger"] = loss },
        };

        var cleanEntry = new SidFontEntry
        {
            Id = "gm:001",
            GmProgram = 1,
            Cells = [new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [MakeCompleteTier()] }],
        };
        var nullMatrixEntry = new SidFontEntry
        {
            Id = "gm:002",
            GmProgram = 2,
            Cells = [new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [MakeCompleteTier() with { CrossEvalMatrix = null }] }],
        };
        var nullAliasLossEntry = new SidFontEntry
        {
            Id = "gm:003",
            GmProgram = 3,
            Cells = [new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [MakeCompleteTier()] }],
            Aliases = new Dictionary<string, SidFontCellAlias>
            {
                ["mid/short/mid/retrigger"] = new() { Target = "mid/long/mid/retrigger", Reason = "cross_eval_fill", EvalLoss = null },
            },
        };
        var replacedEntryOrig = new SidFontEntry
        {
            Id = "gm:004",
            GmProgram = 4,
            Cells = [new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [MakeCompleteTier()] }],
        };

        var initialRefs = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal)
        {
            [cleanEntry.Id] = cleanEntry,
            [nullMatrixEntry.Id] = nullMatrixEntry,
            [nullAliasLossEntry.Id] = nullAliasLossEntry,
            [replacedEntryOrig.Id] = replacedEntryOrig,
        };

        // Note: SidFontEntry.Cells/Aliases and SidFontCell.Tiers are now IReadOnlyList/IReadOnlyDictionary,
        // so direct in-place mutations like `inPlaceEntry.Cells.Add(...)` are prevented at compile time.
        var replacedEntryNew = replacedEntryOrig with { UpdatedUtc = "2026-12-19T00:00:00Z" };

        var currentEntries = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal)
        {
            [cleanEntry.Id] = cleanEntry,
            [nullMatrixEntry.Id] = nullMatrixEntry,
            [nullAliasLossEntry.Id] = nullAliasLossEntry,
            [replacedEntryNew.Id] = replacedEntryNew,
        };

        var (changedIds, finalizeIds) = SidFontBuilderService.ComputePostBuildDirtyEntries(initialRefs, currentEntries);

        Assert.DoesNotContain("gm:001", changedIds);
        Assert.DoesNotContain("gm:001", finalizeIds);

        Assert.Contains("gm:002", finalizeIds);
        Assert.Contains("gm:003", finalizeIds);

        Assert.Contains("gm:004", changedIds);
        Assert.Contains("gm:004", finalizeIds);
    }

    [Fact]
    public void CalibrateTrackLoudness_WithoutSf2_LeavesInstrumentsAndMasterVolUntouched()
    {
        var tables = new SongTables();
        var inst = new InstrumentDef { Id = 1, Name = "Pad", Ad = 0x9A, Sr = 0xD8, BaseProg = 48 };
        var instruments = new List<InstrumentDef> { inst };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 32, Pitch = 60, Vel = 100, Cc7 = 40, Cc11 = 127, Dyn = 0.4, Prog = 48, Progs = [48] },
        };
        var mvOut = new Dictionary<(int ChipIdx, int Row), byte>();

        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            sf2Path: "",
            events,
            percEvents: null,
            secPerRow: 0.07,
            multispeed: 4,
            chipModels: ["8580"],
            new Dictionary<int, int> { [1] = 1 },
            instruments,
            tables,
            allowMasterVol: true,
            residualMasterVolOut: mvOut,
            barRows: 16);

        Assert.Equal((byte)0x9A, inst.Ad);
        Assert.Equal((byte)0xD8, inst.Sr);
        Assert.Empty(mvOut);
    }

    [Fact]
    public void ChannelAllocator_ClassicMode_DoesNotEmitMasterVol()
    {
        var classicInst = new InstrumentDef
        {
            Id = 1,
            Name = "ClassicSaw",
            Ad = 0x0A,
            Sr = 0xC8,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x21, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 16, Pitch = 60, Vel = 100, Dyn = 0.3, Prog = 48, Progs = [48], Trk = 0, Prio = 10, PrefCh = 0, LockCh = 0, ForcedInst = 1 },
            new() { Id = 2, R0 = 16, R1 = 32, Pitch = 64, Vel = 127, Dyn = 1.0, Prog = 80, Progs = [80], Trk = 1, Prio = 10, PrefCh = 1, LockCh = 1, ForcedInst = 1 },
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 32, secPerRow: 0.07, barRows: 16, multispeed: 4,
            numSids: 1, preseededInstruments: [classicInst], preseededWavetables: wt,
            autotune: false, allowClassicFallback: true);

        Assert.DoesNotContain(alloc.ChRows.SelectMany(col => col), row => row.Cmd == Gt2Constants.CmdSetMasterVol);
    }

    private static Dictionary<(int ChipIdx, int Row), byte> RunQuietChipMasterVol(
        string chipModel,
        int eventR0,
        int eventR1,
        int eventInstId,
        double minExcessDb,
        int barRows = 16)
    {
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = eventR0, R1 = eventR1, Pitch = 60, Vel = 100, Dyn = 0.4, Prog = 48, Progs = [48] },
        };
        var mvOut = new Dictionary<(int ChipIdx, int Row), byte>();
        SidFontPostOptimizer.ApplyQuietChipResidualMasterVol(
            events,
            percEvents: null,
            chipModels: [chipModel],
            eventInstMap: new Dictionary<int, int> { [1] = eventInstId },
            instToChip: null,
            chipAffinity: null,
            resolveSectionId: null,
            buildProgKey: null,
            trackChipByIdx: new Dictionary<int, int> { [0] = 0 },
            minExcessByInstId: new Dictionary<int, double> { [1] = minExcessDb },
            achievedDropByInstId: new Dictionary<int, double> { [1] = 0.0 },
            resolveBaseMasterVolAtRow: (_, _) => 15,
            barRows: barRows,
            residualMasterVolOut: mvOut);
        return mvOut;
    }

    [Fact]
    public void QuietChipMasterVol_8580_EmitsAttenuationAnchoredAtFirstOnset()
    {
        var mv = RunQuietChipMasterVol("8580", eventR0: 0, eventR1: 32, eventInstId: 1, minExcessDb: 6.0);

        // 15 * 10^(-6/20) = 7.52 -> 8
        Assert.Equal((byte)8, Assert.Single(mv).Value);
        Assert.True(mv.ContainsKey((0, 0)));
    }

    [Fact]
    public void QuietChipMasterVol_6581_IsDisabled()
    {
        Assert.Empty(RunQuietChipMasterVol("6581", eventR0: 0, eventR1: 32, eventInstId: 1, minExcessDb: 6.0));
    }

    [Fact]
    public void QuietChipMasterVol_ExcessBelowThreshold_IsDisabled()
    {
        Assert.Empty(RunQuietChipMasterVol("8580", eventR0: 0, eventR1: 32, eventInstId: 1, minExcessDb: 2.0));
    }

    [Fact]
    public void QuietChipMasterVol_SpanShorterThanOneBar_IsDisabled()
    {
        Assert.Empty(RunQuietChipMasterVol("8580", eventR0: 0, eventR1: 8, eventInstId: 1, minExcessDb: 6.0, barRows: 16));
    }

    [Fact]
    public void QuietChipMasterVol_UncalibratedInstrumentOnSameSpan_BlocksDrop()
    {
        // Event instrument (id 7) has no residual entry -> the span contains an instrument that is not quiet.
        Assert.Empty(RunQuietChipMasterVol("8580", eventR0: 0, eventR1: 32, eventInstId: 7, minExcessDb: 6.0));
    }

    [Fact]
    public void EstimateSidReleaseTailSec_MatchesMos6581_8580Physics()
    {
        // Matches Monkey Island SL1 Steel Drums (A=3/24ms, D=9/750ms, S=10, R=10/1.500s, gate=73ms):
        // decays from 255 to ~205.6 during gate, then releases down to level 6.0 in ~1.045 s.
        double tailMi = FilterMaskAndCoherencePrimitives.EstimateSidReleaseTailSec(
            baseA: 3, baseD: 9, baseS: 10, baseR: 10, gateSec: 0.073);
        Assert.InRange(tailMi, 1.00, 1.10);

        // Zero and non-finite gates produce zero release tail.
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.EstimateSidReleaseTailSec(3, 9, 10, 10, 0.0), precision: 6);
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.EstimateSidReleaseTailSec(3, 9, 10, 10, double.NaN), precision: 6);
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.EstimateSidReleaseTailSec(3, 9, 10, 10, double.PositiveInfinity), precision: 6);

        // Fast decay to S=0 before gate-off leaves no audible release tail.
        Assert.Equal(0.0, FilterMaskAndCoherencePrimitives.EstimateSidReleaseTailSec(0, 0, 0, 10, 0.50), precision: 6);
    }

    [Fact]
    public void TryPickBetterExistingRegisterSlot_RedirectsOnlyToExistingLowerLossSlotExceedingSeamCost()
    {
        var highLongCell = new SidFontCell { Register = "high", Duration = "long", VelocityBand = "mid", Articulation = "retrigger" };
        var midShortCell = new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger" };
        var midLongCell = new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger" };

        var highLongTier = MakeSimpleTier(
            SidFontTierKinds.Filtered1v, ad: 0x38, sr: 0x5B, loss: 1.495f, wave: 0x21,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 5.079f,
                ["mid/long/mid/retrigger"] = 4.749f,
            });
        var midShortExisting = MakeSimpleTier(
            SidFontTierKinds.Minimal, ad: 0x0A, sr: 0xB8, loss: 1.287f, wave: 0x41,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 1.287f,
            });
        var midShortUnexported = MakeSimpleTier(
            SidFontTierKinds.CrossSid2v, ad: 0x4B, sr: 0x88, loss: 0.599f, wave: 0x51);
        var midLongWorse = MakeSimpleTier(
            SidFontTierKinds.Filtered1v, ad: 0x29, sr: 0xA0, loss: 1.051f, wave: 0x51,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 5.502f,
            });

        var entry = new SidFontEntry { Id = "gm:000", Name = "Acoustic Grand Piano", Category = "keys" };

        // Even though the note's raw tier (midShortUnexported) is not in existingSlots,
        // the already-exported midShortExisting beats highLongTier by > ComputePatchSeamDistance.
        Assert.True(FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
            entry, highLongCell, highLongTier, midShortCell, midShortUnexported,
            [(highLongCell, highLongTier), (midLongCell, midLongWorse), (midShortCell, midShortExisting)],
            out var bestCell, out var bestTier));
        Assert.Same(midShortCell, bestCell);
        Assert.Same(midShortExisting, bestTier);

        // When only midLongWorse (5.502 > 5.079) exists, never redirect away from highLongTier.
        Assert.False(FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
            entry, highLongCell, highLongTier, midShortCell, midShortUnexported,
            [(highLongCell, highLongTier), (midLongCell, midLongWorse)],
            out _, out _));

        // Same-register smoothed note must never trigger cross-register rescue.
        Assert.False(FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
            entry, midLongCell, midLongWorse, midShortCell, midShortUnexported,
            [(midLongCell, midLongWorse), (midShortCell, midShortExisting)],
            out _, out _));

        // A slot outside the note's native register (e.g. high/long for a low/short note) must never be chosen.
        var lowShortCell = new SidFontCell { Register = "low", Duration = "short", VelocityBand = "mid", Articulation = "retrigger" };
        var lowShortTier = MakeSimpleTier(SidFontTierKinds.Dry1v, ad: 0x38, sr: 0xC7, loss: 1.964f, wave: 0x11);
        var midLongForLow = MakeSimpleTier(
            SidFontTierKinds.Filtered1v, ad: 0x29, sr: 0xA0, loss: 1.051f, wave: 0x51,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["low/short/mid/retrigger"] = 7.5f,
            });
        var highLongForLow = MakeSimpleTier(
            SidFontTierKinds.Filtered1v, ad: 0x38, sr: 0x5B, loss: 1.495f, wave: 0x21,
            crossEval: new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["low/short/mid/retrigger"] = 5.048f,
            });
        Assert.False(FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
            entry, midLongCell, midLongForLow, lowShortCell, lowShortTier,
            [(midLongCell, midLongForLow), (highLongCell, highLongForLow)],
            out _, out _));

        // Corrupt or unmeasured default losses (0f, -1f, NaN, +Inf) must never trigger a redirect.
        foreach (float badLoss in new[] { 0f, -1f, float.NaN, float.PositiveInfinity })
        {
            var badTier = MakeSimpleTier(SidFontTierKinds.Minimal, ad: 0x0A, sr: 0xB8, loss: badLoss, wave: 0x41);
            Assert.False(FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
                entry, highLongCell, highLongTier, midShortCell, badTier,
                [(highLongCell, highLongTier), (midShortCell, badTier)],
                out _, out _));
        }

        // entry.CrossEvalMatrix fallback must only apply to the cell's lowest-loss (best) tier.
        var midShortBest = MakeSimpleTier(SidFontTierKinds.CrossSid2v, ad: 0x4B, sr: 0x88, loss: 0.6f, wave: 0x51);
        var midShortSecondary = MakeSimpleTier(SidFontTierKinds.Minimal, ad: 0x0A, sr: 0xB8, loss: 1.5f, wave: 0x41);
        var midLongUnmeasured = MakeSimpleTier(SidFontTierKinds.Minimal, ad: 0x29, sr: 0xA0, loss: 1.8f, wave: 0x41);
        var entryWithCross = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            Category = "keys",
            Cells =
            [
                new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [midShortBest, midLongUnmeasured] },
            ],
            CrossEvalMatrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/long/mid/retrigger"] = new(StringComparer.OrdinalIgnoreCase) { ["mid/short/mid/retrigger"] = 0.9f },
            },
        };
        // Non-best tier (midLongUnmeasured) without its own CrossEvalMatrix must not borrow the best tier's row.
        Assert.False(FilterMaskAndCoherencePrimitives.TryPickBetterExistingRegisterSlot(
            entryWithCross, highLongCell, highLongTier, midShortCell, midShortSecondary,
            [(highLongCell, highLongTier), (midLongCell, midLongUnmeasured)],
            out _, out _));
    }

    [Fact]
    public void ApplyDualVoiceLayering_SkipsFilteredSubLayerWhoseReleaseTailCollidesWithSiblingFilter()
    {
        // Reproduces Monkey Island CLU-7: SL1 Steel Drums (R=A, BP $10) at R=0..1 on SID1 would ring
        // ~1.045 s (~15 rows at 0.073 s/row) into an incompatible #03 Bass (LP $06 RES 7) at R=6 on SID1.V3.
        var tables = new SongTables();
        int AppendStaticFilter(byte mode, byte res, byte cut)
        {
            int fp = tables.FtL.Count + 1;
            tables.FtL.Add(mode);
            tables.FtR.Add((byte)((res << 4) | 0x07));
            tables.FtL.Add(0x00);
            tables.FtR.Add(cut);
            tables.AppendFtJump(0);
            return fp;
        }

        int fpBp = AppendStaticFilter(Gt2Constants.FilterBp, res: 10, cut: 0x10);
        int fpLp = AppendStaticFilter(Gt2Constants.FilterLp, res: 7, cut: 0x06);

        var instruments = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Primary",
                Ad = 0x11,
                Sr = 0xF3,
                FtPtr = fpBp,
                ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: false, LayerVol: 15)],
            },
            new() { Id = 2, Name = "SL1 Steel Drums", Ad = 0x39, Sr = 0xAA, FtPtr = fpBp },
            new() { Id = 3, Name = "SF Electric Bas", Ad = 0x44, Sr = 0xF4, FtPtr = fpLp },
            new() { Id = 4, Name = "Dry Blocker", Ad = 0x09, Sr = 0x00, FtPtr = 0 },
        };

        const int totalRows = 16;
        const int numCh = 3;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chInstAt[c] = new int[totalRows];
        }

        var evPrimary = new QuantizedEvent { Id = 1, Trk = 1, Pitch = 72, R0 = 0, R1 = 1, Dyn = 1.0, Prog = 114, Progs = [114] };
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        chActiveEv[0][0] = evPrimary;
        chInstAt[0][0] = 1;

        // Occupy ch2 at row 0 so ch1 is the only free sibling candidate for SL1; ch2 enters LP $06 at row 6.
        var evDry = new QuantizedEvent { Id = 3, Trk = 2, Pitch = 60, R0 = 0, R1 = 1, Dyn = 0.5, Prog = 0, Progs = [0] };
        chRows[2][0] = new TrackerRow { Note = 0x64, Inst = 4 };
        chActiveEv[2][0] = evDry;
        chInstAt[2][0] = 4;

        var evBass = new QuantizedEvent { Id = 2, Trk = 0, Pitch = 40, R0 = 6, R1 = 12, Dyn = 1.0, Prog = 33, Progs = [33] };
        chRows[2][6] = new TrackerRow { Note = 0x50, Inst = 3 };
        for (int r = 6; r < 12; r++)
        {
            chActiveEv[2][r] = evBass;
            chInstAt[2][r] = 3;
        }

        int placed = Stage3Fx.ApplyDualVoiceLayering(
            chRows, chActiveEv, chInstAt,
            totalRows: totalRows,
            instruments: instruments,
            instMaxWtRel: new Dictionary<int, int>(),
            tables: tables,
            multispeed: 4,
            secPerRow: 0.073,
            chipModels: ["8580"]);

        // Only sibling voice on SID1 is ch1 (ch2 enters LP $06 RES 7 at row 6 during SL1's release tail).
        Assert.Equal(0, placed);
        Assert.Equal(0, chRows[1][0].Inst);
    }
}
