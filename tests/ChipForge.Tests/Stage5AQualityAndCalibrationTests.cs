using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class Stage5AQualityAndCalibrationTests
{
    [Fact]
    public unsafe void GenomeTables_F1F2Portamento_AllocatesDeduplicatedStblRows_SurvivesTablePruner_AndRoundTrips()
    {
        var tables = new SongTables();
        var emitter = new TableEmitter();
        var instruments = new List<InstrumentDef>();

        var g = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0x38,
            GateTimer = 2,
            FirstWave = 0x09,
            WtLen = 5,
            WtLoop = -1,
            PtInit = 0x0800,
            MaxGateSec = 0.5f,
            DurRows = 4,
        };
        g.WtWave[0] = 0x11; g.WtNote[0] = 0xC6;
        g.WtWave[1] = 0x60; g.WtNote[1] = 0xA4;
        g.WtWave[2] = 0xF5; g.WtNote[2] = 0x03;
        g.WtWave[3] = 0xF2; g.WtNote[3] = 0x18; // Raw portamento down speed 0x18
        g.WtWave[4] = 0xF1; g.WtNote[4] = 0xA2; // Raw portamento up speed 0xA2

        int? id = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in g, "Kick Drum", baseProg: null, isPerc: true);
        Assert.NotNull(id);
        var ins = instruments[id.Value - 1];

        // WTBL must store 1-based STBL pointers (NOT raw 0x18 / 0xA2).
        int wtStart = ins.WtPtr - 1;
        byte ptrDown = tables.WtR[wtStart + 3];
        byte ptrUp = tables.WtR[wtStart + 4];
        Assert.InRange(ptrDown, (byte)1, (byte)tables.StL.Count);
        Assert.InRange(ptrUp, (byte)1, (byte)tables.StL.Count);
        Assert.Equal((byte)0x00, tables.StL[ptrDown - 1]);
        Assert.Equal((byte)0x18, tables.StR[ptrDown - 1]);
        Assert.Equal((byte)0x00, tables.StL[ptrUp - 1]);
        Assert.Equal((byte)0xA2, tables.StR[ptrUp - 1]);

        // ReadGenomeDetailed must dereference STBL back to raw 8-bit speeds cleanly.
        var (rtG, _, approx, _) = GenomeTables.ReadGenomeDetailed(ins, tables, multispeed: 4);
        Assert.False(approx);
        Assert.Equal((byte)0x18, rtG.WtNote[3]);
        Assert.Equal((byte)0xA2, rtG.WtNote[4]);

        // TablePruner must preserve both portamento speeds instead of zeroing to F2:00 / F1:00.
        var pat = new List<TrackerRow>
        {
            new() { Note = Gt2Constants.NoteMin + 24, Inst = (byte)ins.Id },
            new() { Note = Gt2Constants.NoteRest },
        };
        var (pInsts, _, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            instruments, [pat], tables, multispeed: 4, scaleClassicWt: false);
        TablePruner.Validate6502Tables(pTables, pInsts, throwOnNoWaveform: true);

        var pIns = Assert.Single(pInsts);
        var (postG, _, postApprox, _) = GenomeTables.ReadGenomeDetailed(pIns, pTables, multispeed: 4);
        Assert.False(postApprox);
        Assert.Equal((byte)0x18, postG.WtNote[3]);
        Assert.Equal((byte)0xA2, postG.WtNote[4]);
    }

    [Fact]
    public void TablePruner_StblOverflow_QuantizesNearestSimplePortamentoRowsWithin255Limit()
    {
        var tables = new SongTables();
        var instruments = new List<InstrumentDef>();
        var pat = new List<TrackerRow>();

        // Create 260 distinct (0x00, speed) STBL rows referenced via 0xF2 in WTBL.
        // Note: 1-byte WtR can hold 1..255; add 10 vibrato rows + 250 portamento rows = 260 STBL rows via CmdPortaDown + WTBL.
        for (int v = 0; v < 10; v++)
        {
            tables.StL.Add((byte)(0x80 | (2 + v * 2)));
            tables.StR.Add((byte)(3 + (v % 4)));
        }
        for (int s = 1; s <= 250; s++)
        {
            tables.StL.Add(0x00);
            tables.StR.Add((byte)s);
        }

        // Reference all 260 STBL rows: 10 via vibrato StPtr on instruments, 245 via WTBL 0xF2, plus 5 via pattern CmdPortaDown.
        for (int i = 0; i < 10; i++)
        {
            int wtPtr = tables.WtL.Count + 1;
            tables.WtL.Add(0x21); tables.WtR.Add(0x00);
            tables.AppendWtJump(0);
            instruments.Add(new InstrumentDef
            {
                Id = i + 1,
                Name = $"Vib{i}",
                Ad = 0x09,
                Sr = 0xA4,
                WtPtr = wtPtr,
                StPtr = i + 1,
                VibDelay = 4,
                GateTimer = 2,
                FirstWave = 0x09,
            });
            pat.Add(new TrackerRow { Note = Gt2Constants.NoteMin + 36, Inst = (byte)(i + 1) });
        }

        // One drum instrument referencing STBL pointers 11..255 via pattern CmdPortaDown.
        for (int ptr = 11; ptr <= 255; ptr++)
            pat.Add(new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdPortaDown, Data = (byte)ptr });

        // Add one more STBL entry referenced by another instrument's StPtr > 255? No, test 256+ directly via StPtr=256..260!
        for (int extra = 256; extra <= 260; extra++)
        {
            int id = instruments.Count + 1;
            instruments.Add(new InstrumentDef
            {
                Id = id,
                Name = $"Extra{extra}",
                Ad = 0x09,
                Sr = 0xA4,
                WtPtr = instruments[0].WtPtr,
                StPtr = extra,
                GateTimer = 2,
                FirstWave = 0x09,
            });
            pat.Add(new TrackerRow { Note = Gt2Constants.NoteMin + 36, Inst = (byte)id });
        }

        var (pInsts, _, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            instruments, [pat], tables, multispeed: 4, scaleClassicWt: false);

        Assert.True(pTables.StL.Count <= Gt2Constants.MaxTableRows,
            $"Pruned STBL must fit within 255 rows, got {pTables.StL.Count}");
        TablePruner.Validate6502Tables(pTables, pInsts, throwOnNoWaveform: true);
    }

    [Fact]
    public void ApplyRingmodBells_SkipsSidFontPercussion_AndDoesNotOverwriteWith81CA5500()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x81); tables.WtR.Add(0xDF);
        tables.AppendWtJump(0);

        var sfCymbal = new InstrumentDef
        {
            Id = 1,
            Name = "SF Dr Ride Cymb",
            Ad = 0x0A,
            Sr = 0x1A,
            WtPtr = 1,
            GateTimer = 2,
            FirstWave = 0x09,
            IsAutotunedPerc = true,
            SidFontEntryId = "perc:51",
            SidFontCellKey = "mid/short/mid/retrigger",
        };
        var instruments = new List<InstrumentDef> { sfCymbal };
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        var chInstAt = new int[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
            chActiveEv[c] = new QuantizedEvent?[8];
            chInstAt[c] = new int[8];
        }
        chRows[0][0] = new TrackerRow { Note = Gt2Constants.NoteMin + 24, Inst = 1 };
        chInstAt[0][0] = 1;
        var percMeta = new Dictionary<(int Ch, int Row), PercPlacedMeta>
        {
            [(0, 0)] = new PercPlacedMeta(GmPrograms.PercCymbal, 1, 0, 4, 100, 51),
        };

        int applied = Stage3Fx.ApplyRingmodBells(
            chRows, chActiveEv, chInstAt, totalRows: 8, instruments,
            instMaxWtRel: new Dictionary<int, int> { [1] = 0 },
            tables, secPerRow: 0.08, multispeed: 4,
            chTailRing: null, percPlacedMeta: percMeta, sidModel: "8580");

        Assert.Equal(0, applied);
        Assert.Equal((byte)1, chRows[0][0].Inst);
        Assert.DoesNotContain(instruments, i => i.Name == "RingMod Silent");
    }

    [Fact]
    public unsafe void SelectExportableBestTier_ExcludesSingleLayerRingSync_PreservesMultiLayerAndDry()
    {
        var rmGenome = new NativeSidGenome { Ad = 0x0A, Sr = 0x84, GateTimer = 2, FirstWave = 0x09, WtLen = 1, WtLoop = -1 };
        rmGenome.WtWave[0] = 0x17; // Tri + Ring + Sync (HasModBits == true!)
        rmGenome.WtNote[0] = 0x00;

        var cleanGenome = new NativeSidGenome { Ad = 0x0A, Sr = 0x84, GateTimer = 2, FirstWave = 0x09, WtLen = 1, WtLoop = -1 };
        cleanGenome.WtWave[0] = 0x21;
        cleanGenome.WtNote[0] = 0x00;

        var rmTier = new SidFontTier
        {
            Kind = SidFontTierKinds.SameChip2v,
            Voices = 2,
            Chips = ["8580"],
            Loss = 0.20f,
            Layers = [new SidFontLayer { Chip = "8580", Genome = SidFontGenomeData.FromNative(in rmGenome) }],
        };
        var cleanTier = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            Loss = 0.45f,
            Layers = [new SidFontLayer { Chip = "8580", Genome = SidFontGenomeData.FromNative(in cleanGenome) }],
        };
        var cell = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            VelocityBand = "mid",
            Articulation = "retrigger",
            Tiers = [rmTier, cleanTier],
        };

        Assert.True(SidFontAutotuneHook.IsUnexportableRingSyncTier(rmTier));
        Assert.False(SidFontAutotuneHook.IsUnexportableRingSyncTier(cleanTier));

        var sel = SidFontAutotuneHook.SelectExportableBestTier(cell, availableVoices: 3, availableChips: ["8580"], filterAllowed: true);
        Assert.NotNull(sel);
        Assert.Equal(SidFontTierKinds.Dry1v, sel!.Tier.Kind);
    }

    [Fact]
    public void DualVoiceLayering_SkipsOutOfRangeDetuneCents_NeverClampsToDissonantInterval()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x11); tables.WtR.Add(0x00); tables.AppendWtJump(0);
        tables.WtL.Add(0x11); tables.WtR.Add(0x02); tables.AppendWtJump(0); // +2st remainder paired with -60st detune!

        var subInst = new InstrumentDef
        {
            Id = 2, Name = "SL1 Lead", Ad = 0x05, Sr = 0x93, WtPtr = 3, GateTimer = 2, FirstWave = 0x09,
        };
        var primInst = new InstrumentDef
        {
            Id = 1,
            Name = "SF Lead",
            Ad = 0x05,
            Sr = 0x93,
            WtPtr = 1,
            GateTimer = 2,
            FirstWave = 0x09,
            DualLayerInstId = 2,
            ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: false, TargetChipOffset: 0, DetuneCents: -5991.5f, LayerVol: 10)],
        };

        var instruments = new List<InstrumentDef> { primInst, subInst };
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        var chInstAt = new int[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
            chActiveEv[c] = new QuantizedEvent?[8];
            chInstAt[c] = new int[8];
        }
        // Pitch 60 + (-60) = 0 < 12 -> out of range! Must be skipped, NOT clamped to MIDI 12 (+2st dissonant).
        chRows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + (60 - Gt2Constants.MidiNoteOffset)), Inst = 1 };
        chInstAt[0][0] = 1;
        chActiveEv[0][0] = new QuantizedEvent { Id = 1, R0 = 0, R1 = 4, Pitch = 60, Vel = 100, Dyn = 1.0, Prog = 87, Trk = 0 };

        int layered = Stage3Fx.ApplyDualVoiceLayering(
            chRows, chActiveEv, chInstAt, totalRows: 8, instruments,
            instMaxWtRel: new Dictionary<int, int> { [1] = 0, [2] = 2 },
            audibilityMap: null, chTailRing: null, tables: tables, multispeed: 4);

        Assert.Equal(0, layered);
        Assert.Equal(Gt2Constants.NoteRest, chRows[1][0].Note);
        Assert.Equal(Gt2Constants.NoteRest, chRows[2][0].Note);
    }

    [Fact]
    public void FilterSovereignty_CountsActiveUsedInstruments_Not71ClassicSlots()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.AppendWtJump(0);
        // Active per-note filter at FTBL row 1 (LP cut=0x30 mask=0x07)
        tables.FtL.Add(0x90); tables.FtR.Add(0x07);
        tables.FtL.Add(0x00); tables.FtR.Add(0x30);
        tables.AppendFtJump(0);
        // Distinct section filter at FTBL row 4 (LP cut=0x60 mask=0x07)
        tables.FtL.Add(0x90); tables.FtR.Add(0x07);
        tables.FtL.Add(0x00); tables.FtR.Add(0x60);
        tables.AppendFtJump(0);

        // Start with 71 unused classic slots + 1 active SidFont instrument at ID 72 (high/long SR=93)
        // and 1 unrelated dry instrument at ID 73 (mid/short SR=02, same BaseProg=87).
        var instruments = new List<InstrumentDef>();
        for (int i = 1; i <= 71; i++)
            instruments.Add(new InstrumentDef { Id = i, Name = $"Classic{i}", Ad = 0x09, Sr = 0xA4, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 });
        instruments.Add(new InstrumentDef
        {
            Id = 72, Name = "SF Lead HighLong", BaseProg = 87, Ad = 0x05, Sr = 0x93, WtPtr = 1, FtPtr = 1,
            IsPerNoteFilter = true, SidFontEntryId = "gm:087", SidFontCellKey = "high/long/mid/retrigger",
            GateTimer = 2, FirstWave = 0x09,
        });
        instruments.Add(new InstrumentDef
        {
            Id = 73, Name = "SF Lead MidShort", BaseProg = 87, Ad = 0x1A, Sr = 0x02, WtPtr = 1, FtPtr = 0,
            IsPerNoteFilter = false, SidFontEntryId = "gm:087", SidFontCellKey = "mid/short/mid/retrigger",
            GateTimer = 2, FirstWave = 0x09,
        });

        var chRows = new TrackerRow[3][];
        for (int c = 0; c < 3; c++)
            chRows[c] = Enumerable.Range(0, 8).Select(_ => new TrackerRow { Note = Gt2Constants.NoteRest }).ToArray();
        // Row 0 has a conflicting 0x0A section filter on Ch0 while Ch1 plays Inst 72; Ch1 also plays Inst 72 at row 4 without conflict.
        chRows[0][0] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 4 };
        chRows[1][0] = new TrackerRow { Note = Gt2Constants.NoteMin + 48, Inst = 72 };
        chRows[1][4] = new TrackerRow { Note = Gt2Constants.NoteMin + 50, Inst = 72 };

        Stage3Fx.EnforceChipZeroFilterConflicts(
            chRows, totalRows: 8, instruments, tables, chipChTuple: null, dryTwinFallbacks: null);

        // Because only 1 active instrument was used (far below 63!), FilterSovereignty must clone Inst 72 (preserving SR=93!)
        // rather than triggering the 63-slot emergency fallback to Inst 73 (SR=02)!
        byte resolvedInstId = chRows[1][0].Inst;
        Assert.NotEqual((byte)73, resolvedInstId);
        var resolvedDef = instruments.Single(i => i.Id == resolvedInstId);
        Assert.Equal((byte)0x93, resolvedDef.Sr);
        Assert.Equal(0, resolvedDef.FtPtr);
    }

    [Fact]
    public void ArrangementTrellis_PercussionProtectsChipMasterVol_FromQuietSubLayerCrash()
    {
        // On 2-SID 8580 with active percussion on chip 1 (last chip), a quiet melodic sub-layer (LayerVol=2)
        // must NOT crash chip 1's $D418 MasterVol to 2/15.
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.AppendWtJump(0);

        var padSub = new InstrumentDef { Id = 2, Name = "SL1 Pad", Ad = 0x8A, Sr = 0xA8, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
        var padPrim = new InstrumentDef
        {
            Id = 1,
            Name = "SF Pad",
            BaseProg = 50,
            Ad = 0x8A,
            Sr = 0xA8,
            WtPtr = 1,
            GateTimer = 2,
            FirstWave = 0x09,
            PrimaryLayerVol = 15,
            DualLayerInstId = 2,
            ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: true, TargetChipOffset: 1, DetuneCents: 0f, LayerVol: 2)],
        };
        var instruments = new List<InstrumentDef> { padPrim, padSub };

        var ev = new QuantizedEvent { Id = 1, R0 = 0, R1 = 16, Pitch = 60, Vel = 100, Dyn = 0.8, Prog = 50, Trk = 0 };
        var percEvs = Enumerable.Range(0, 8)
            .Select(i => new QuantizedEvent { Id = 100 + i, R0 = i * 2, R1 = i * 2 + 1, Pitch = 36, RawDrumNote = 36, Vel = 110, Dyn = 1.0, Trk = 9, IsDrum = true })
            .ToList();

        var phrases = PhraseSegmenter.SegmentPhrases([ev], totalRows: 16, barRows: 8, secPerRow: 0.12, sf2Path: null, percEvents: percEvs);
        var analyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            [ev], secPerRow: 0.12, sidFontStack: null, numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, multispeed: 4);
        var analysisByTrack = analyses.ToDictionary(a => a.TrackIndex);
        var trellis = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analysisByTrack, instruments, tables, sidFontStack: null,
            numSids: 2, chipModels: ["8580", "8580"], filterAllowed: true, layering: true, multispeed: 4,
            baselineEventInstMap: new Dictionary<int, int> { [1] = 1 },
            stereoStage: StereoStageMode.Orchestral, allowDynamicMasterVol: true, audibilityMode: AudibilityMode.Conservative);

        Assert.NotEmpty(trellis.PhraseDecisions);
        byte percChipMv = trellis.PhraseDecisions[0].ChipMasterVols.GetValueOrDefault(1, (byte)15);
        Assert.True(percChipMv >= 12, $"Percussion chip $D418 must stay high (>=12) despite quiet sub-layer, got {percChipMv}");
    }

    [Fact]
    public void LoudnessProfiler_MeasureNoteEffectiveLufs_IsContinuousAcrossBaseS6And7()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable");

        var filtOff = new NativeFilterSpec();
        var gS7 = new NativeSidGenome { Ad = 0x28, Sr = 0x74, GateTimer = 2, FirstWave = 0x09, WtLen = 1, WtLoop = -1, PtInit = 0x0800 };
        var gS6 = new NativeSidGenome { Ad = 0x28, Sr = 0x64, GateTimer = 2, FirstWave = 0x09, WtLen = 1, WtLoop = -1, PtInit = 0x0800 };
        unsafe
        {
            gS7.WtWave[0] = 0x21; gS7.WtNote[0] = 0x00;
            gS6.WtWave[0] = 0x21; gS6.WtNote[0] = 0x00;
        }

        double lufsS7 = LoudnessProfiler.MeasureGenomeEffectiveLufs(in gS7, in filtOff, midiPitch: 60, gateSec: 0.50f, is6581: false, multispeed: 4);
        double lufsS6 = LoudnessProfiler.MeasureGenomeEffectiveLufs(in gS6, in filtOff, midiPitch: 60, gateSec: 0.50f, is6581: false, multispeed: 4);

        // Lowering S from 7 -> 6 must monotonically lower (never jump higher!) continuous note LUFS.
        Assert.True(lufsS6 <= lufsS7 + 0.1, $"Continuous LUFS must decrease from S=7 ({lufsS7:F2}) to S=6 ({lufsS6:F2})");
        Assert.True(lufsS7 - lufsS6 < 3.0, $"Continuous LUFS step S=7 -> S=6 must be smooth (got {lufsS7 - lufsS6:F2} dB)");
    }

    private static string WriteMinimalTestSf2(params int[] gmPrograms)
    {
        var progs = gmPrograms.Length > 0 ? gmPrograms.Distinct().OrderBy(p => p).ToArray() : [0];
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        static byte[] MakeChunk(string id, byte[] payload)
        {
            using var c = new MemoryStream();
            using var w = new BinaryWriter(c);
            w.Write(System.Text.Encoding.ASCII.GetBytes(id));
            w.Write((uint)payload.Length);
            w.Write(payload);
            if ((payload.Length & 1) != 0) w.Write((byte)0);
            return c.ToArray();
        }
        static byte[] MakeList(string listType, byte[] body)
        {
            var payload = new byte[4 + body.Length];
            System.Text.Encoding.ASCII.GetBytes(listType).CopyTo(payload, 0);
            body.CopyTo(payload, 4);
            return MakeChunk("LIST", payload);
        }
        static byte[] FixedName(string s)
        {
            var b = new byte[20];
            var ascii = System.Text.Encoding.ASCII.GetBytes(s);
            Array.Copy(ascii, b, Math.Min(ascii.Length, 19));
            return b;
        }
        static byte[] Concat(params byte[][] parts)
        {
            var outBuf = new byte[parts.Sum(p => p.Length)];
            int off = 0;
            foreach (var p in parts) { p.CopyTo(outBuf, off); off += p.Length; }
            return outBuf;
        }

        byte[] info = Concat(
            MakeChunk("ifil", [2, 0, 1, 0]),
            MakeChunk("isng", System.Text.Encoding.ASCII.GetBytes("EMU8000\0")),
            MakeChunk("INAM", System.Text.Encoding.ASCII.GetBytes("TestSF2\0")));

        const int nSamp = 200;
        var smplMs = new MemoryStream((nSamp + 46) * 2);
        using (var sw = new BinaryWriter(smplMs))
        {
            for (int i = 0; i < nSamp; i++)
            {
                double v = Math.Sin((i / 50.0) * 2.0 * Math.PI);
                sw.Write((short)Math.Round(v * 16000.0));
            }
            for (int i = 0; i < 46; i++) sw.Write((short)0);
        }
        byte[] sdta = MakeChunk("smpl", smplMs.ToArray());

        var phdrMs = new MemoryStream();
        var pbagMs = new MemoryStream();
        var pgenMs = new MemoryStream();
        using (var pw = new BinaryWriter(phdrMs))
        using (var pbw = new BinaryWriter(pbagMs))
        using (var pgw = new BinaryWriter(pgenMs))
        {
            for (int i = 0; i < progs.Length; i++)
            {
                pw.Write(FixedName($"Prog{progs[i]}"));
                pw.Write((ushort)progs[i]); // preset
                pw.Write((ushort)0);        // bank 0
                pw.Write((ushort)i);        // bag index
                pw.Write(new byte[12]);

                pbw.Write((ushort)i);       // gen index
                pbw.Write((ushort)0);       // mod index

                pgw.Write((ushort)41);      // instrument oper
                pgw.Write((ushort)0);       // inst 0
            }
            pw.Write(FixedName("EOP"));
            pw.Write((ushort)0);
            pw.Write((ushort)0);
            pw.Write((ushort)progs.Length);
            pw.Write(new byte[12]);

            pbw.Write((ushort)progs.Length);
            pbw.Write((ushort)0);

            pgw.Write((ushort)0);
            pgw.Write((ushort)0);
        }

        var instMs = new MemoryStream();
        using (var iw = new BinaryWriter(instMs))
        {
            iw.Write(FixedName("TestInst")); iw.Write((ushort)0);
            iw.Write(FixedName("EOI")); iw.Write((ushort)1);
        }
        var ibagMs = new MemoryStream();
        using (var ibw = new BinaryWriter(ibagMs))
        {
            ibw.Write((ushort)0); ibw.Write((ushort)0);
            ibw.Write((ushort)3); ibw.Write((ushort)0);
        }
        var igenMs = new MemoryStream();
        using (var igw = new BinaryWriter(igenMs))
        {
            igw.Write((ushort)54); igw.Write((ushort)1);  // sampleModes = loop
            igw.Write((ushort)58); igw.Write((ushort)69); // overridingRootKey = 69
            igw.Write((ushort)53); igw.Write((ushort)0);  // sampleID = 0
            igw.Write((ushort)0); igw.Write((ushort)0);
        }
        var shdrMs = new MemoryStream();
        using (var shw = new BinaryWriter(shdrMs))
        {
            shw.Write(FixedName("Sine"));
            shw.Write((uint)0);
            shw.Write((uint)nSamp);
            shw.Write((uint)0);
            shw.Write((uint)nSamp);
            shw.Write((uint)22050);
            shw.Write((byte)69);
            shw.Write((sbyte)0);
            shw.Write((ushort)0);
            shw.Write((ushort)1);
            shw.Write(new byte[46]);
        }

        byte[] pdta = Concat(
            MakeChunk("phdr", phdrMs.ToArray()),
            MakeChunk("pbag", pbagMs.ToArray()),
            MakeChunk("pmod", new byte[10]),
            MakeChunk("pgen", pgenMs.ToArray()),
            MakeChunk("inst", instMs.ToArray()),
            MakeChunk("ibag", ibagMs.ToArray()),
            MakeChunk("imod", new byte[10]),
            MakeChunk("igen", igenMs.ToArray()),
            MakeChunk("shdr", shdrMs.ToArray()));

        byte[] body = Concat(
            System.Text.Encoding.ASCII.GetBytes("sfbk"),
            MakeList("INFO", info),
            MakeList("sdta", sdta),
            MakeList("pdta", pdta));

        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write((uint)body.Length);
        bw.Write(body);

        string path = Path.Combine(Path.GetTempPath(), $"chipforge_stage5a_test_{Guid.NewGuid():N}.sf2");
        File.WriteAllBytes(path, ms.ToArray());
        return path;
    }

    [Fact]
    public void SidFontPostOptimizer_CalibrateTrackLoudnessAgainstSf2_AttenuatesSlowDecayPadAndPluckWithoutSmearingAttack()
    {
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available for SF2 loudness calibration tests");
        string sf2 = WriteMinimalTestSf2(26, 50, 87);
        try
        {
            var tables = new SongTables();
            tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.AppendWtJump(0);

            // Track 0: Loud foreground Lead (CC7=100, Vel=120, Bass/Lead)
            // Track 1: Quiet background slow-decay SynthStrings pad (CC7=30, AD=9E = 15s decay, SR=EA)
            // Track 2: Quiet background BaseS==0 pluck (CC7=30, AD=0A, SR=04)
            var instLead = new InstrumentDef { Id = 1, Name = "Lead", BaseProg = 87, Ad = 0x05, Sr = 0x93, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instPad = new InstrumentDef { Id = 2, Name = "SynthStrings", BaseProg = 50, Ad = 0x9E, Sr = 0xEA, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instPluck = new InstrumentDef { Id = 3, Name = "Pluck", BaseProg = 26, Ad = 0x0A, Sr = 0x04, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instruments = new List<InstrumentDef> { instLead, instPad, instPluck };

            var evs = new List<QuantizedEvent>
            {
                new() { Id = 1, R0 = 0, R1 = 8, Pitch = 72, Vel = 120, Cc7 = 100, Cc11 = 127, Dyn = 1.0, Prog = 87, Trk = 0 },
                new() { Id = 2, R0 = 0, R1 = 16, Pitch = 60, Vel = 100, Cc7 = 30, Cc11 = 127, Dyn = 0.25, Prog = 50, Trk = 1 },
                new() { Id = 3, R0 = 0, R1 = 8, Pitch = 55, Vel = 90, Cc7 = 30, Cc11 = 127, Dyn = 0.22, Prog = 26, Trk = 2 },
            };
            var eventInstMap = new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 3 };

            SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
                sf2, evs, percEvents: null, secPerRow: 0.08, multispeed: 4,
                chipModels: ["8580"], eventInstMap, instruments, tables);

            // Foreground lead stays untouched at full volume.
            Assert.Equal((byte)0x93, instLead.Sr);

            // Slow-decay pad (AD=9E SR=EA) must lower S AND shorten slow Decay proportionally so it leaves the 0xFF Attack peak!
            Assert.True(instPad.BaseS < 0x0E, $"Quiet pad S should be attenuated below 14, got {instPad.BaseS}");
            Assert.True((instPad.Ad & 0x0F) < 0x0E, $"Quiet slow-decay pad D should be shortened below 14, got {instPad.Ad & 0x0F}");

            // BaseS==0 pluck (AD=0A SR=04) must shorten D while NEVER smearing Attack (A must remain 0!).
            Assert.Equal(0, (instPluck.Ad >> 4) & 0x0F);
            Assert.True((instPluck.Ad & 0x0F) < 0x0A, $"Quiet BaseS==0 pluck D should be shortened below 10, got {instPluck.Ad & 0x0F}");
        }
        finally
        {
            try { File.Delete(sf2); } catch { }
        }
    }

    [Fact]
    public void BuildJointPatchMoves_LeadVoiceNeverProposesWaveformSelfContrast()
    {
        var leadGenome = new NativeSidGenome
        {
            Ad = 0x05,
            Sr = 0x94,
            PtInit = 0x0800,
            WtLen = 1,
            WtLoop = -1,
            GateTimer = 2,
            FirstWave = 0x09,
        };
        unsafe
        {
            leadGenome.WtWave[0] = 0x41; // Pulse
            leadGenome.WtNote[0] = 0x00;
        }

        var leadMoves = SongMixPostOptimizer.BuildJointPatchMoves(in leadGenome, in leadGenome, isBassRole: false, gateSec: 0.40f, isLeadVoice: true);
        var accMoves = SongMixPostOptimizer.BuildJointPatchMoves(in leadGenome, in leadGenome, isBassRole: false, gateSec: 0.40f, isLeadVoice: false);

        // Lead voice may refine ADSR Sustain/Release, but must NOT swap its own waveform family or PW against itself.
        Assert.NotEmpty(leadMoves);
        unsafe
        {
            Assert.All(leadMoves, m =>
            {
                Assert.Equal((byte)0x41, m.WtWave[0]);
                Assert.Equal((ushort)0x0800, m.PtInit);
            });
            // Accompaniment sharing Pulse with Lead MUST still get waveform/PW contrast moves.
            Assert.Contains(accMoves, m => (m.WtWave[0] & 0xF0) != 0x40);
            Assert.Contains(accMoves, m => m.PtInit != 0x0800);
        }
    }

    [Fact]
    public void SidFontPostOptimizer_CalibrateTrackLoudnessAgainstSf2_AttenuatesSubLayerBaseS1AndHonorsMasterVolCredit()
    {
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available for SF2 loudness calibration tests");
        string sf2 = WriteMinimalTestSf2(50, 87);
        try
        {
            var tables = new SongTables();
            tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.AppendWtJump(0);

            // Track 0: Loud foreground Lead on Chip 0 (MasterVol=15)
            // Track 1: Quiet pad with BaseS==1 (AD=4C SR=14) + sub-layer (Id=3, AD=4C SR=E4) on Chip 0 (MasterVol=15)
            // Track 2: Quiet pad (AD=4C SR=E4) on Chip 0 (MasterVol=15) -> full S attenuation
            // Track 3: Identical quiet pad (AD=4C SR=E4) on Chip 1 where $D418 MasterVol is already 3/15 (~ -14 dB) -> less S attenuation
            var instLead = new InstrumentDef { Id = 1, Name = "Lead", BaseProg = 87, Ad = 0x05, Sr = 0x93, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instBaseS1 = new InstrumentDef
            {
                Id = 2, Name = "QuietBaseS1", BaseProg = 50, Ad = 0x4C, Sr = 0x14, WtPtr = 1, GateTimer = 2, FirstWave = 0x09,
                DualLayerInstId = 3,
                ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 3, CrossChip: false, TargetChipOffset: 0, DetuneCents: 0f, LayerVol: 12)],
            };
            var instSub = new InstrumentDef { Id = 3, Name = "QuietSub", BaseProg = 50, Ad = 0x4C, Sr = 0xE4, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instFullMvChip = new InstrumentDef { Id = 4, Name = "FullMvChipPad", BaseProg = 50, Ad = 0x4C, Sr = 0xE4, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instLowMvChip = new InstrumentDef { Id = 5, Name = "LowMvChipPad", BaseProg = 50, Ad = 0x4C, Sr = 0xE4, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instruments = new List<InstrumentDef> { instLead, instBaseS1, instSub, instFullMvChip, instLowMvChip };

            var evs = new List<QuantizedEvent>
            {
                new() { Id = 1, R0 = 0, R1 = 8, Pitch = 72, Vel = 120, Cc7 = 100, Cc11 = 127, Dyn = 1.0, Prog = 87, Trk = 0 },
                new() { Id = 2, R0 = 0, R1 = 16, Pitch = 60, Vel = 100, Cc7 = 30, Cc11 = 127, Dyn = 0.25, Prog = 50, Trk = 1 },
                new() { Id = 3, R0 = 0, R1 = 16, Pitch = 60, Vel = 100, Cc7 = 30, Cc11 = 127, Dyn = 0.25, Prog = 50, Trk = 2 },
                new() { Id = 4, R0 = 0, R1 = 16, Pitch = 60, Vel = 100, Cc7 = 30, Cc11 = 127, Dyn = 0.25, Prog = 50, Trk = 3 },
            };
            var eventInstMap = new Dictionary<int, int> { [1] = 1, [2] = 2, [3] = 4, [4] = 5 };
            var instToChip = new Dictionary<int, int> { [1] = 0, [2] = 0, [3] = 0, [4] = 0, [5] = 1 };
            var mvTimeline = new Dictionary<(int ChipIdx, int Row), byte> { [(1, 0)] = 3 };

            SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
                sf2, evs, percEvents: null, secPerRow: 0.08, multispeed: 4,
                chipModels: ["8580", "8580"], eventInstMap, instruments, tables,
                instToChip: instToChip, chipMasterVolTimeline: mvTimeline);

            // BaseS==1 instrument must shorten slow Decay without raising Attack.
            Assert.Equal(4, (instBaseS1.Ad >> 4) & 0x0F);
            Assert.True((instBaseS1.Ad & 0x0F) < 0x0C, $"BaseS==1 quiet instrument must shorten Decay < 12, got {instBaseS1.Ad & 0x0F}");

            // Sub-layer (Id=3) must also be attenuated alongside its primary (Id=2).
            Assert.True(instSub.BaseS < 0x0E, $"Sub-layer BaseS should be attenuated below 14, got {instSub.BaseS}");

            // Chip-1 pad already at $D418=3/15 (-14 dB) must be attenuated strictly LESS than identical Chip-0 pad (at $D418=15/15).
            Assert.True(instLowMvChip.BaseS > instFullMvChip.BaseS,
                $"Chip-1 pad already attenuated via $D418=3 should keep higher Sustain ({instLowMvChip.BaseS}) than identical Chip-0 pad ({instFullMvChip.BaseS})");
        }
        finally
        {
            try { File.Delete(sf2); } catch { }
        }
    }

    [Fact]
    public void SidFontPostOptimizer_CalibrateTrackLoudnessAgainstSf2_IgnoresDrumOffsetsAndPreservesFastAttackSustainFloor()
    {
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available for SF2 loudness calibration tests");
        string sf2 = WriteMinimalTestSf2(26, 50, 87);
        try
        {
            var tables = new SongTables();
            tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.AppendWtJump(0);

            // Track 0: Foreground Lead (AD=0F, SR=64)
            // Track 1: Quiet background fast-attack melodic voice (AD=0F, SR=84) -> must never collapse to S=1
            // Perc: Loud SF2 drum (CC7=110) must NOT pull melodic fgOffsets downward.
            var instLead = new InstrumentDef { Id = 1, Name = "Lead", BaseProg = 87, Ad = 0x0F, Sr = 0x64, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instMel = new InstrumentDef { Id = 2, Name = "Ocarina", BaseProg = 50, Ad = 0x0F, Sr = 0x84, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 };
            var instruments = new List<InstrumentDef> { instLead, instMel };

            var evs = new List<QuantizedEvent>
            {
                new() { Id = 1, R0 = 0, R1 = 4, Pitch = 74, Vel = 96, Cc7 = 65, Cc11 = 127, Dyn = 0.43, Prog = 87, Trk = 0 },
                new() { Id = 2, R0 = 0, R1 = 16, Pitch = 60, Vel = 127, Cc7 = 30, Cc11 = 127, Dyn = 0.25, Prog = 50, Trk = 1 },
            };
            var perc = new List<QuantizedEvent>
            {
                new() { Id = 10, R0 = 0, R1 = 2, Pitch = 36, RawDrumNote = 36, Vel = 127, Cc7 = 110, Cc11 = 127, Dyn = 1.0, Prog = 0, Trk = 9 },
            };
            var eventInstMap = new Dictionary<int, int> { [1] = 1, [2] = 2 };

            SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
                sf2, evs, perc, secPerRow: 0.05, multispeed: 4,
                chipModels: ["8580"], eventInstMap, instruments, tables);

            // Foreground lead must stay untouched even with a loud SF2 drum present.
            Assert.Equal((byte)0x0F, instLead.Ad);
            Assert.Equal((byte)0x64, instLead.Sr);
            // Fast-attack melodic voice (A==0, BaseS>=4) must never be crushed to S<=1.
            Assert.True(instMel.BaseS >= 2, $"Fast-attack melodic sustain must stay >= 2, got {instMel.BaseS}");
        }
        finally
        {
            try { File.Delete(sf2); } catch { }
        }
    }

    [Fact]
    public void LoudnessProfiler_MeasureGenomeEffectiveLufs_UsesUnnormalizedResonantGainAndVelocityDyn()
    {
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available");

        var g = new NativeSidGenome
        {
            Ad = 0x44, Sr = 0xF4, FirstWave = 0xFF, GateTimer = 0x81, PtInit = 0x0800, WtLen = 1, WtLoop = -1,
        };
        unsafe { g.WtWave[0] = 0x41; g.WtNote[0] = 0x00; }

        var fHighQ = new NativeFilterSpec
        {
            FiltEnabled = 1, FiltMode = 0xB0, FiltCutoff = 0x04, FiltRes = 15, FiltVoiceMask = 0x07,
        };
        var fLowQ = new NativeFilterSpec
        {
            FiltEnabled = 1, FiltMode = 0xB0, FiltCutoff = 0x04, FiltRes = 0, FiltVoiceMask = 0x07,
        };

        double lufsHighQ = LoudnessProfiler.MeasureGenomeEffectiveLufs(in g, in fHighQ, 43, 0.45f, is6581: false, multispeed: 4, calibrationOffsetDb: 0.0, velocityDyn: 1.0f);
        double lufsLowQ = LoudnessProfiler.MeasureGenomeEffectiveLufs(in g, in fLowQ, 43, 0.45f, is6581: false, multispeed: 4, calibrationOffsetDb: 0.0, velocityDyn: 1.0f);
        double lufsQuietDyn = LoudnessProfiler.MeasureGenomeEffectiveLufs(in g, in fHighQ, 43, 0.45f, is6581: false, multispeed: 4, calibrationOffsetDb: 0.0, velocityDyn: 0.25f);

        // Compare unnormalized MeasureGenomeEffectiveLufs (0 dB offset) against peak-normalized chipforge_synth_genome
        // to prove resonant >1.0 peaks are no longer crushed by peak normalization.
        var normBuf = new float[(int)(1.2 * 22050) + 256];
        nuint written;
        unsafe
        {
            fixed (float* pNorm = normBuf)
            {
                written = NativeDsp.chipforge_synth_genome(
                    in g, in fHighQ, 43, 0.45f, 1.0f, 1, 22050u, 0, 4, 1, pNorm, (nuint)normBuf.Length, out _);
            }
        }
        int normLen = Math.Clamp((int)written, 0, normBuf.Length);
        double lufsHighQNorm = LoudnessProfiler.MeasureNoteEffectiveLufs(normBuf.AsSpan(0, normLen), 22050u);

        // Unnormalized synthesis must expose the real high-Q resonant loudness boost (strictly louder than
        // both peak-normalized rendering and Res=0) AND respond to velocityDyn!
        Assert.True(lufsHighQ > lufsHighQNorm + 0.3, $"Unnormalized resonant bass ({lufsHighQ:F2} dB) must exceed peak-normalized ({lufsHighQNorm:F2} dB)");
        Assert.True(lufsHighQ > lufsLowQ + 1.5, $"High-Q resonant bass ({lufsHighQ:F2} dB) must measure >1.5 dB louder than Res=0 ({lufsLowQ:F2} dB)");
        Assert.True(lufsHighQ > lufsQuietDyn + 4.0, $"velDyn=1.0 ({lufsHighQ:F2} dB) must measure >4 dB louder than velDyn=0.25 ({lufsQuietDyn:F2} dB)");
    }

    [Fact]
    public void FilterSovereignty_ReleaseTailProtection_NarrowsMaskInsteadOfGlobalBypass()
    {
        // Reproduces SID3_V2 HiHat (R=7 = 240ms tail, filtered BP) hitting Key-Off while SID3_V3 plays a dry Bass Drum:
        // Stage3Fx must NOT emit global [90:00] bypass that rips the filter off SID3_V2's audible release tail!
        var tables = new SongTables();
        tables.WtL.Add(0x81); tables.WtR.Add(0xDF); tables.AppendWtJump(0);
        // FT@1: BP Res=6 Mask=0x07 (before narrowing), Cut=0xB9
        int fpHiHat = tables.FtL.Count + 1;
        tables.FtL.Add(0xA0); tables.FtR.Add(0x67);
        tables.FtL.Add(0x00); tables.FtR.Add(0xB9);
        tables.AppendFtJump(0);

        var instHiHat = new InstrumentDef
        {
            Id = 1, Name = "SF Dr HiHat", Ad = 0x07, Sr = 0x27, WtPtr = 1, FtPtr = fpHiHat,
            IsPerNoteFilter = true, IsAutotunedPerc = true, GateTimer = 2, FirstWave = 0x09,
        };
        var instDryHiHat = new InstrumentDef
        {
            Id = 2, Name = "Dry HiHat", Ad = 0x07, Sr = 0x27, WtPtr = 1, FtPtr = 0,
            IsPerNoteFilter = false, IsAutotunedPerc = true, IsExplicitlyDryLayer = true, GateTimer = 2, FirstWave = 0x09,
        };
        var instDryKick = new InstrumentDef
        {
            Id = 3, Name = "Dry Kick", Ad = 0x09, Sr = 0x36, WtPtr = 1, FtPtr = 0,
            IsPerNoteFilter = false, IsAutotunedPerc = true, IsExplicitlyDryLayer = true, GateTimer = 2, FirstWave = 0x09,
        };
        var instruments = new List<InstrumentDef> { instHiHat, instDryHiHat, instDryKick };

        const int totalRows = 12;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray();
            chActiveEv[c] = new QuantizedEvent?[totalRows];
        }

        // Row 0: Ch1 starts filtered HiHat (R=7, mask=0x07) while all 3 FX columns are busy on Row 0,
        // so hardware loads instHiHat.FtPtr (mask=0x07) directly via ownerLoadedFp.
        // Row 1: Ch1 hits Key-Off (===), entering its audible 240ms release tail, while Ch2 starts a dry Kick.
        // FilterSovereignty must narrow the mask on Row 1 (keeping bit 1 for Ch1's release tail and clearing bit 2 for dry Ch2),
        // NEVER firing global [90:00] bypass (mask == 0x00).
        var evHh = new QuantizedEvent { Id = 11, R0 = 0, R1 = 1, Pitch = 60, Vel = 100, Dyn = 1.0, IsDrum = true };
        var evKick = new QuantizedEvent { Id = 10, R0 = 1, R1 = 5, Pitch = 36, Vel = 110, Dyn = 1.0, IsDrum = true };
        chRows[0][0] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetTempo, Data = 0x06 };
        chRows[1][0] = new TrackerRow { Note = 0x90, Inst = 1, Cmd = Gt2Constants.CmdSetAd, Data = 0x07 };
        chRows[2][0] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetMasterVol, Data = 0x0F };
        chRows[1][1] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        chRows[2][1] = new TrackerRow { Note = 0x78, Inst = 3 };
        chActiveEv[1][0] = evHh;
        for (int r = 1; r < 5; r++) chActiveEv[2][r] = evKick;

        var origInstFp = new Dictionary<int, int> { [1] = fpHiHat };
        var dryTwins = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(2, 0.35) };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows, chActiveEv, totalRows, instruments, tables, origInstFp,
            secFtMap: null, getSecIdFn: _ => 0, multispeed: 4, barRows: 16,
            dryTwinFallbacks: dryTwins, secPerRow: 0.06);

        bool foundFilterCmd = false;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][1].Cmd == Gt2Constants.CmdSetFilterPtr)
            {
                foundFilterCmd = true;
                int fp = chRows[c][1].Data;
                Assert.True(fp >= 1 && fp <= tables.FtR.Count);
                byte mask = (byte)(tables.FtR[fp - 1] & 0x07);
                Assert.True((mask & 0x02) != 0, $"Row 1 0x0A filter mask 0x{mask:X2} stripped bit 1 during Ch1 release tail!");
                Assert.True((mask & 0x04) == 0, $"Row 1 0x0A filter mask 0x{mask:X2} leaked filter onto dry Ch2!");
            }
        }
        Assert.True(foundFilterCmd, "Expected a 0x0A filter command on Row 1 to narrow the filter mask for Ch1's release tail while excluding dry Ch2.");
    }

    [Fact]
    public void CoherencePrimitives_HasEnvelopeOrPitchDiscontinuity_DetectsPluckAndOffPitchBlip()
    {
        var gSust = new NativeSidGenome { Ad = 0x05, Sr = 0x63, WtLen = 1, WtLoop = -1, GateTimer = 7, FirstWave = 0x09 };
        var gPluck = new NativeSidGenome { Ad = 0x19, Sr = 0x02, WtLen = 1, WtLoop = -1, GateTimer = 7, FirstWave = 0x09 };
        var gBlip = new NativeSidGenome { Ad = 0x05, Sr = 0x63, WtLen = 3, WtLoop = -1, GateTimer = 7, FirstWave = 0x09 };
        unsafe
        {
            gSust.WtWave[0] = 0x11; gSust.WtNote[0] = 0x00;
            gPluck.WtWave[0] = 0x11; gPluck.WtNote[0] = 0x00;
            gBlip.WtWave[0] = 0x11; gBlip.WtNote[0] = 0x00;
            gBlip.WtWave[1] = 0x11; gBlip.WtNote[1] = 0x02; // +2st off-pitch blip
            gBlip.WtWave[2] = 0x11; gBlip.WtNote[2] = 0x00;
        }

        var tSust = new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Layers = [new SidFontLayer { Chip = "8580", Genome = SidFontGenomeData.FromNative(in gSust) }] };
        var tPluck = new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Layers = [new SidFontLayer { Chip = "8580", Genome = SidFontGenomeData.FromNative(in gPluck) }] };
        var tBlip = new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Layers = [new SidFontLayer { Chip = "8580", Genome = SidFontGenomeData.FromNative(in gBlip) }] };

        Assert.True(FilterMaskAndCoherencePrimitives.HasEnvelopeOrPitchDiscontinuity(tSust, tPluck));
        Assert.True(FilterMaskAndCoherencePrimitives.HasEnvelopeOrPitchDiscontinuity(tSust, tBlip));
        Assert.False(FilterMaskAndCoherencePrimitives.HasEnvelopeOrPitchDiscontinuity(tSust, tSust));
    }

    [Fact]
    public void ArrangementTrellis_BeamSearchProtectsForegroundMelodyMasterVolAndAccountsFor3VoicePolyphony()
    {
        // 3-SID phrase with: Track 0 foreground melody (Lead), Track 1 3-note polyphonic quiet Guitar chords, Track 2 Bass, plus Percussion.
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00); tables.AppendWtJump(0);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Lead", BaseProg = 87, Ad = 0x05, Sr = 0x93, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 },
            new() { Id = 2, Name = "Guitar", BaseProg = 26, Ad = 0x25, Sr = 0x62, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 },
            new() { Id = 3, Name = "Bass", BaseProg = 33, Ad = 0x44, Sr = 0xE4, WtPtr = 1, GateTimer = 2, FirstWave = 0x09 },
        };

        var evs = new List<QuantizedEvent>();
        int eid = 1;
        for (int r = 0; r < 16; r += 2)
        {
            // Track 0: Foreground Melody
            evs.Add(new QuantizedEvent { Id = eid++, R0 = r, R1 = r + 2, Pitch = 74, Vel = 115, Cc7 = 100, Dyn = 0.95, Prog = 87, Trk = 0, IsMelodyRole = true });
            // Track 1: 3-note simultaneous Guitar chord (quiet accompaniment)
            evs.Add(new QuantizedEvent { Id = eid++, R0 = r, R1 = r + 2, Pitch = 59, Vel = 70, Cc7 = 35, Dyn = 0.25, Prog = 26, Trk = 1, IsAccompaniment = true });
            evs.Add(new QuantizedEvent { Id = eid++, R0 = r, R1 = r + 2, Pitch = 62, Vel = 70, Cc7 = 35, Dyn = 0.25, Prog = 26, Trk = 1, IsAccompaniment = true });
            evs.Add(new QuantizedEvent { Id = eid++, R0 = r, R1 = r + 2, Pitch = 67, Vel = 70, Cc7 = 35, Dyn = 0.25, Prog = 26, Trk = 1, IsAccompaniment = true });
            // Track 2: Bass
            evs.Add(new QuantizedEvent { Id = eid++, R0 = r, R1 = r + 2, Pitch = 43, Vel = 110, Cc7 = 100, Dyn = 0.90, Prog = 33, Trk = 2, IsBassRole = true });
        }
        var percEvs = Enumerable.Range(0, 8)
            .Select(i => new QuantizedEvent { Id = 1000 + i, R0 = i * 2, R1 = i * 2 + 1, Pitch = 36, RawDrumNote = 36, Vel = 110, Dyn = 1.0, Trk = 9, IsDrum = true })
            .ToList();

        var phrases = PhraseSegmenter.SegmentPhrases(evs, totalRows: 16, barRows: 8, secPerRow: 0.08, sf2Path: null, percEvents: percEvs);
        Assert.NotEmpty(phrases);
        // Intra-track polyphony for 3-note Guitar chords must be detected as 3!
        Assert.Equal(3, phrases[0].TrackAmbitus[1].P90PolyVoices);

        // Simulate real SF2 loudness gap (Guitar 14 dB quieter than Lead/Bass)
        phrases[0].TrackAmbitus[0].RawSf2LufsDb = -26.0;
        phrases[0].TrackAmbitus[1].RawSf2LufsDb = -40.0;
        phrases[0].TrackAmbitus[2].RawSf2LufsDb = -26.0;

        var analyses = ArrangementTrellisOptimizer.AnalyzeTrackAmbitusAndCoherence(
            evs, secPerRow: 0.08, sidFontStack: null, numSids: 3, chipModels: ["8580", "8580", "8580"], filterAllowed: true, multispeed: 4);
        var baseMap = evs.ToDictionary(e => e.Id, e => e.Trk + 1);
        var trellis = ArrangementTrellisOptimizer.OptimizeArrangement(
            phrases, analyses.ToDictionary(a => a.TrackIndex), instruments, tables, sidFontStack: null,
            numSids: 3, chipModels: ["8580", "8580", "8580"], filterAllowed: true, layering: true, multispeed: 4,
            baselineEventInstMap: baseMap, stereoStage: StereoStageMode.Orchestral,
            allowDynamicMasterVol: true, audibilityMode: AudibilityMode.Conservative);

        var dec = trellis.PhraseDecisions[0];
        int leadChip = dec.TrackPrimaryChips[0];
        int guitarChip = dec.TrackPrimaryChips[1];
        // 3-voice quiet Guitar must NOT crowd Lead's chip, and Lead's chip $D418 must stay at full 15!
        Assert.NotEqual(leadChip, guitarChip);
        Assert.Equal((byte)15, dec.ChipMasterVols.GetValueOrDefault(leadChip, (byte)15));
    }

    [Fact]
    public void Stage5B_DynamicDrumProbeLength_ScalesFromShortKickToLongCrashCymbal()
    {
        const uint sr = 48_000;
        int fullLen = (int)(1.25f * sr);

        // 1. Silent probe -> minimum floor (0.32 s)
        var silent = new float[fullLen];
        int silentLen = SidFontBuilderService.ComputeDynamicDrumProbeLength(silent, sr);
        Assert.InRange(silentLen / (float)sr, 0.31f, 0.33f);

        // 2. Short kick/snare (exponential decay tau = 35 ms -> -36.5 dB at ~145 ms -> quantized <= 0.45 s)
        var shortKick = new float[fullLen];
        for (int i = 0; i < fullLen; i++)
            shortKick[i] = MathF.Sin(2f * MathF.PI * 110f * i / sr) * MathF.Exp(-i / (sr * 0.035f));
        int kickLen = SidFontBuilderService.ComputeDynamicDrumProbeLength(shortKick, sr);
        Assert.InRange(kickLen / (float)sr, 0.32f, 0.45f);

        // 3. Long crash cymbal (exponential decay tau = 450 ms -> still loud at 1.25 s -> capped <= 1.25 s)
        var longCrash = new float[fullLen];
        for (int i = 0; i < fullLen; i++)
            longCrash[i] = MathF.Sin(2f * MathF.PI * 3400f * i / sr) * MathF.Exp(-i / (sr * 0.45f));
        int crashLen = SidFontBuilderService.ComputeDynamicDrumProbeLength(longCrash, sr);
        Assert.InRange(crashLen / (float)sr, 1.00f, 1.25f);
    }

    [Fact]
    public void Stage5B_ComputeDynamicDrumProbeLength_HandlesShortAndEmptyArraysSafely()
    {
        const uint sr = 48_000;
        Assert.Equal(0, SidFontBuilderService.ComputeDynamicDrumProbeLength([], sr));

        var shortLoud = new float[100];
        for (int i = 0; i < shortLoud.Length; i++)
            shortLoud[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / sr);
        Assert.Equal(100, SidFontBuilderService.ComputeDynamicDrumProbeLength(shortLoud, sr));

        var shortSilent = new float[100];
        Assert.Equal(100, SidFontBuilderService.ComputeDynamicDrumProbeLength(shortSilent, sr));
    }

    [Fact]
    public unsafe void Stage5B_RenderTierExactDuration_PreservesDynamicDrumTailAbove059s()
    {
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available");

        const uint sr = 22_050;
        const float gateSec = 0.14f;
        const float totalSec = 1.20f;
        int minExpectedSamples = (int)(1.15 * sr);
        int tailStartSample = (int)(0.70 * sr);

        var gSaw = new NativeSidGenome
        {
            Ad = 0x00,
            Sr = 0xFC,
            GateTimer = 2,
            FirstWave = 0x09,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0800,
            MaxGateSec = 1.5f,
            DurRows = 16,
        };
        gSaw.WtWave[0] = 0x21; // Saw + gate
        gSaw.WtNote[0] = 0x00;

        var gNoise = new NativeSidGenome
        {
            Ad = 0x00,
            Sr = 0xFC,
            GateTimer = 2,
            FirstWave = 0x09,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0800,
            MaxGateSec = 1.5f,
            DurRows = 16,
        };
        gNoise.WtWave[0] = 0x81; // Noise + gate
        gNoise.WtNote[0] = 0x00;

        NativeFilterSpec flatFilter = default;
        var layerSaw = SidFontLayer.FromNative(in gSaw, in flatFilter, "8580");
        var layerNoise = SidFontLayer.FromNative(in gNoise, in flatFilter, "8580");

        var tier1 = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            Layers = [layerSaw],
        };
        var tier2 = new SidFontTier
        {
            Kind = SidFontTierKinds.CrossSid2v,
            Voices = 2,
            Chips = ["8580", "8580"],
            Layers = [layerSaw, layerNoise],
        };

        foreach (var tier in new[] { tier1, tier2 })
        {
            var (visMono, _) = SidFontRenderer.RenderTierMonoAndVisual(
                tier, midiPitch: 48, gateSec: gateSec, velocityDyn: 1.0f,
                multispeed: 1, sampleRate: sr, aaDecimation: true, totalSecOverride: totalSec);
            Assert.True(
                visMono.Length >= minExpectedSamples,
                $"RenderTierMonoAndVisual({tier.Kind}) returned {visMono.Length} samples (< {minExpectedSamples})");
            double visTailEnergy = 0.0;
            for (int i = tailStartSample; i < visMono.Length; i++)
                visTailEnergy += (double)visMono[i] * visMono[i];
            Assert.True(visTailEnergy > 1e-6, $"RenderTierMonoAndVisual({tier.Kind}) tail energy after 0.70s was {visTailEnergy}");

            var loudMono = SidFontBuilderService.RenderTierMonoForLoudness(
                tier, midiPitch: 48, gateSec: gateSec, velocityDyn: 1.0f,
                multispeed: 1, sampleRate: sr, is6581: false, aaDecimation: true, totalSecOverride: totalSec);
            Assert.True(
                loudMono.Length >= minExpectedSamples,
                $"RenderTierMonoForLoudness({tier.Kind}) returned {loudMono.Length} samples (< {minExpectedSamples})");
            double loudTailEnergy = 0.0;
            for (int i = tailStartSample; i < loudMono.Length; i++)
                loudTailEnergy += (double)loudMono[i] * loudMono[i];
            Assert.True(loudTailEnergy > 1e-6, $"RenderTierMonoForLoudness({tier.Kind}) tail energy after 0.70s was {loudTailEnergy}");
        }
    }

    [Fact]
    public void SidFontLayer_WithSustain_UpdatesHexGenomeAndPreservesMetadata()
    {
        var g = new NativeSidGenome
        {
            Ad = 0x0A, Sr = 0xE4, FirstWave = 0x41, GateTimer = 2, PtInit = 0x0800, WtLen = 1, WtLoop = -1,
        };
        unsafe { g.WtWave[0] = 0x41; g.WtNote[0] = 0x00; }
        var f = default(NativeFilterSpec);
        var layer = SidFontLayer.FromNative(in g, in f, "8580", detuneCents: 3.5f, layerVol: 12);

        // No-op returns same instance.
        Assert.Same(layer, layer.WithSustain(0x0E));

        // Updates Sustain nibble while preserving Release, Ad, DetuneCents, LayerVol, and GenomeHex sync.
        var updated = layer.WithSustain(0x03);
        Assert.Equal((byte)0x34, updated.ResolveGenome().Sr);
        Assert.Equal((byte)0x0A, updated.ResolveGenome().Ad);
        Assert.Equal((byte)0x34, updated.Genome!.Sr);
        Assert.Equal(3.5f, updated.DetuneCents);
        Assert.Equal((byte)12, updated.LayerVol);

        // Clamps out-of-range Sustain values cleanly.
        Assert.Equal((byte)0x04, layer.WithSustain(-5).ResolveGenome().Sr);
        Assert.Equal((byte)0xF4, layer.WithSustain(99).ResolveGenome().Sr);
    }

    [Fact]
    public void SidFontPostOptimizer_ComputePass2MinTargetDecay_IsSmoothMonotonicAndGateProportional()
    {
        // Monotonically non-increasing as baseS grows from 0 (pluck) to 14 (sustained pad).
        int prev = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 12, baseS: 0, gateSec: 0.24);
        for (int s = 1; s <= 14; s++)
        {
            int cur = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 12, baseS: s, gateSec: 0.24);
            Assert.True(cur <= prev, $"minTargetD must not jump upward at S={s}: prev={prev}, cur={cur}");
            Assert.InRange(cur, 3, 12);
            prev = cur;
        }

        // No abrupt jump between baseS=3 and baseS=4.
        int dS3 = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 12, baseS: 3, gateSec: 0.18);
        int dS4 = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 12, baseS: 4, gateSec: 0.18);
        Assert.True(Math.Abs(dS3 - dS4) <= 1, $"Expected smooth transition S=3 ({dS3}) vs S=4 ({dS4})");

        // baseS=3, baseD=6 at short gate must still allow decay reduction below 6.
        int dShort6 = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 6, baseS: 3, gateSec: 0.18);
        Assert.True(dShort6 < 6, $"baseS=3, baseD=6 should not be frozen at 6 (got {dShort6})");

        // Longer gate raises or preserves decay floor for decaying plucks.
        int dShortGate = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 12, baseS: 2, gateSec: 0.10);
        int dLongGate = SidFontPostOptimizer.ComputePass2MinTargetDecay(baseD: 12, baseS: 2, gateSec: 0.30);
        Assert.True(dLongGate >= dShortGate, $"Longer gate ({dLongGate}) should preserve >= decay than shorter gate ({dShortGate})");
    }

    [Fact]
    public void Stage2Percussion_ExtraLayers_RespectLayerVolAndTargetChipOffset()
    {
        var tables = new SongTables();
        tables.WtL.Add(0x81); tables.WtR.Add(0xDF); tables.AppendWtJump(0);

        var primaryCym = new InstrumentDef
        {
            Id = 1, Name = "SF Dr Ride", Ad = 0x09, Sr = 0x8A, WtPtr = 1, GateTimer = 2, FirstWave = 0x09,
            IsAutotunedPerc = true, PrimaryLayerVol = 15,
            ExtraLayers = [new ExtraVoiceLayerSpec(InstId: 2, CrossChip: true, TargetChipOffset: 2, DetuneCents: 0f, LayerVol: 7)],
            DrumLayerInstId = 2,
        };
        var subCym = new InstrumentDef
        {
            Id = 2, Name = "SL1 Ride", Ad = 0x09, Sr = 0x8A, WtPtr = 1, GateTimer = 2, FirstWave = 0x09,
            IsAutotunedPerc = true, PrimaryLayerVol = 7,
        };
        var instruments = new List<InstrumentDef> { primaryCym, subCym };

        const int numCh = 9; // 3 SIDs
        const int totalRows = 8;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = Enumerable.Range(0, totalRows).Select(_ => new TrackerRow { Note = 0xBD }).ToArray();
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
        }

        // Quiet Ride hit (Vel=55 < 65) must STILL spawn its jointly-optimized ExtraLayers sub-layer,
        // with LayerVol=7 scaling PercVelFx SR downward below 0x8A, and TargetChipOffset=2 placing
        // it on a different chip from the primary Ride hit.
        var percEvents = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 2, Pitch = 51, RawDrumNote = 51, Prog = GmPrograms.PercCymbal, Vel = 55, Dyn = 0.5, IsDrum = true },
        };
        var percMap = new Dictionary<int, int> { [51] = 1 };
        var placedMeta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();

        Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows: 8, chRows, chActiveEv,
            chPitchAt, chR0At, chInstAt, instruments, new Dictionary<int, int>(),
            percPlacedMeta: placedMeta, percInstMap: percMap, tables: tables,
            multispeed: 4, allowClassicFallback: false);

        int primaryCh = -1;
        int subCh = -1;
        for (int c = 0; c < numCh; c++)
        {
            if (chRows[c][0].Inst == 1) primaryCh = c;
            if (chRows[c][0].Inst == 2) subCh = c;
        }
        Assert.True(primaryCh >= 0, "Primary Ride hit must be placed.");
        Assert.True(subCh >= 0, "Jointly-optimized ExtraLayers drum sub-layer must be placed even at Vel < 65.");
        int ownChip = primaryCh / 3;
        int expectedSubChip = (ownChip + 2) % 3;
        Assert.Equal(expectedSubChip, subCh / 3);
        Assert.Equal(0x06, chRows[subCh][0].Cmd);
        Assert.True(((chRows[subCh][0].Data >> 4) & 0x0F) < 8,
            $"LayerVol=7 must attenuate sub-layer Sustain below 8, got SR=0x{chRows[subCh][0].Data:X2}");
    }

    [Fact]
    public void RefineShortSustainIdentifiabilityCore_IgnoresStaleLossAndStopsAfterWorsenStreak()
    {
        var baseGenome = new NativeSidGenome { Ad = 0x18, Sr = 0xC2, FirstWave = 0x09 }; // D=8 (300ms > 180ms), S=12
        var baseFilter = default(NativeFilterSpec);
        var staleTier = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Loss = 0.25f, // artificially stale/low Loss compared to fresh eval 2.0f
            LoudnessDb = -12.0f,
            SpecDeltaDb = 4.0f,
            SpecCorr2D = 0.9f,
            Layers = [SidFontLayer.FromNative(in baseGenome, in baseFilter, "8580")],
        };

        var probedSustains = new List<int>();
        var list = new List<SidFontTier> { staleTier };
        SidFontBuilderService.RefineShortSustainIdentifiabilityCore(
            list,
            shortGateSec: 0.18f,
            (tier, isUpper) =>
            {
                int s = (tier.Layers[0].ResolveGenome().Sr >> 4) & 0x0F;
                if (!isUpper)
                    probedSustains.Add(s);
                // Minimum is at S=9 (short=1.80, upper=1.40 -> obj=1.60), then monotonically worsens
                // by >0.05 on upper at S=8,7,6 so worsenStreak=3 stops before probing S<=5.
                return s switch
                {
                    12 => isUpper ? 2.20f : 2.00f,
                    11 => isUpper ? 2.00f : 1.95f,
                    10 => isUpper ? 1.70f : 1.88f,
                    9 => isUpper ? 1.40f : 1.80f,
                    8 => isUpper ? 1.50f : 1.85f,
                    7 => isUpper ? 1.65f : 1.92f,
                    6 => isUpper ? 1.80f : 2.00f,
                    _ => isUpper ? 0.50f : 0.50f, // must never be reached due to early-stop
                };
            });

        int finalS = (list[0].Layers[0].ResolveGenome().Sr >> 4) & 0x0F;
        Assert.Equal(9, finalS);
        Assert.Equal(1.80f, list[0].Loss, 3);
        Assert.Null(list[0].LoudnessDb);
        Assert.Null(list[0].SpecDeltaDb);
        Assert.Null(list[0].SpecCorr2D);
        Assert.DoesNotContain(5, probedSustains);
        Assert.Equal([12, 11, 10, 9, 8, 7, 6], probedSustains);
    }

    [Fact]
    public void RefineShortVibratoIdentifiabilityCore_ClearsDormantAndDeadButKeepsGenuineVibrato()
    {
        // At 4x (200 Hz), vibdelay=36 -> 0.175s (>= 0.09s probe threshold, dormant on 0.18s short),
        // vibdelay=140 -> 0.695s (>= 0.69s upperTotalSec, provably dead across the entire short bucket).
        var dormantG = new NativeSidGenome { Ad = 0x3F, Sr = 0x0A, FirstWave = 0x09, HasVib = 1, VibDelay = 36, VibCmp = 40, VibShift = 2 };
        var genuineG = new NativeSidGenome { Ad = 0x19, Sr = 0xA4, FirstWave = 0x09, HasVib = 1, VibDelay = 24, VibCmp = 16, VibShift = 6 };
        var deadG = new NativeSidGenome { Ad = 0x3D, Sr = 0x45, FirstWave = 0x09, HasVib = 1, VibDelay = 140, VibCmp = 16, VibShift = 4 };
        var f = default(NativeFilterSpec);

        var list = new List<SidFontTier>
        {
            new() { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.80f, LossBreakdown = new SidFontLossBreakdown(), LoudnessDb = -10f, SpecDeltaDb = 2f, SpecCorr2D = 0.9f, Layers = [SidFontLayer.FromNative(in dormantG, in f, "8580")] },
            new() { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.70f, LoudnessDb = -10f, SpecDeltaDb = 2f, SpecCorr2D = 0.9f, Layers = [SidFontLayer.FromNative(in genuineG, in f, "8580")] },
            new() { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.60f, LoudnessDb = -10f, SpecDeltaDb = 2f, SpecCorr2D = 0.9f, Layers = [SidFontLayer.FromNative(in deadG, in f, "8580")] },
        };

        SidFontBuilderService.RefineShortVibratoIdentifiabilityCore(
            list,
            shortGateSec: 0.18f,
            upperTotalSec: 0.69f,
            multispeed: 4,
            (tier, isUpper) =>
            {
                var g = tier.Layers[0].ResolveGenome();
                if (g.Ad == 0x3F) // dormant siren: identical on 0.18s, explodes on 0.44s with vib
                    return g.HasVib != 0 ? (isUpper ? 2.10f : 0.95f) : (isUpper ? 0.95f : 0.95f);
                if (g.Ad == 0x19) // genuine delayed vibrato: clearing hurts 0.44s objective
                    return g.HasVib != 0 ? (isUpper ? 0.60f : 0.70f) : (isUpper ? 1.40f : 0.72f);
                throw new InvalidOperationException("Provably dead vibrato must be cleared without extra eval.");
            });

        var resDormant = list[0].Layers[0].ResolveGenome();
        Assert.Equal(0, resDormant.HasVib);
        Assert.Equal(0, resDormant.VibDelay);
        Assert.Equal(0, resDormant.VibCmp);
        Assert.Equal(0, resDormant.VibShift);
        Assert.Equal(0.95f, list[0].Loss, 3);
        Assert.Null(list[0].LossBreakdown);
        Assert.Null(list[0].LoudnessDb);

        var resGenuine = list[1].Layers[0].ResolveGenome();
        Assert.Equal(1, resGenuine.HasVib);
        Assert.Equal(24, resGenuine.VibDelay);
        Assert.Equal(16, resGenuine.VibCmp);
        Assert.Equal(6, resGenuine.VibShift);
        Assert.Equal(0.70f, list[1].Loss, 3);
        Assert.NotNull(list[1].LoudnessDb);

        var resDead = list[2].Layers[0].ResolveGenome();
        Assert.Equal(0, resDead.HasVib);
        Assert.Equal(0, resDead.VibDelay);
        Assert.Equal(0, resDead.VibCmp);
        Assert.Equal(0, resDead.VibShift);

        // multispeed == 0 -> 0.5x PAL_FPS (~25.06 Hz), so maxUpperFrames = round(0.69 * 25.06) = 17.
        // vibdelay = 18 > 17 is provably dead, while vibdelay = 17 stays live for probing.
        var ms0DeadG = new NativeSidGenome { Ad = 0x3D, Sr = 0x45, FirstWave = 0x09, HasVib = 1, VibDelay = 18, VibCmp = 4, VibShift = 4 };
        var ms0LiveG = new NativeSidGenome { Ad = 0x3D, Sr = 0x45, FirstWave = 0x09, HasVib = 1, VibDelay = 17, VibCmp = 4, VibShift = 4 };
        var ms0List = new List<SidFontTier>
        {
            new() { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.60f, Layers = [SidFontLayer.FromNative(in ms0DeadG, in f, "8580")] },
            new() { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.60f, Layers = [SidFontLayer.FromNative(in ms0LiveG, in f, "8580")] },
        };
        SidFontBuilderService.RefineShortVibratoIdentifiabilityCore(
            ms0List,
            shortGateSec: 0.18f,
            upperTotalSec: 0.69f,
            multispeed: 0,
            (tier, isUpper) =>
            {
                var g = tier.Layers[0].ResolveGenome();
                return g.HasVib != 0 ? (isUpper ? 0.50f : 0.60f) : (isUpper ? 1.20f : 0.60f);
            });
        Assert.Equal(0, ms0List[0].Layers[0].ResolveGenome().HasVib);
        Assert.Equal(1, ms0List[1].Layers[0].ResolveGenome().HasVib);
    }
}
