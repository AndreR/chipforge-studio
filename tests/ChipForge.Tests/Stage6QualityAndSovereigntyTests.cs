using System;
using System.Collections.Generic;
using System.Linq;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class Stage6QualityAndSovereigntyTests
{
    [Fact]
    public void HighSpeedMultiplexing_SkippedOnMultiSidAndSidFont_NoOctaveArpeggioClones()
    {
        static void AssertNoOctaveCloneForBass(int numSids)
        {
            var sfBass = new InstrumentDef
            {
                Id = 72,
                Name = "SF Bass",
                Ad = 0x09,
                Sr = 0xD8, // BaseS = 13
                GateTimer = Gt2Constants.DefaultGateTimer,
                FirstWave = Gt2Constants.FirstWaveTestGate,
                IsAutotunedMelodic = true,
                BaseProg = 33,
                SidFontEntryId = "gm_033",
            };
            var preseededWavetables = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
            {
                [72] = [(0x21, 0x00), (Gt2Constants.TableEndJump, 0x01)],
            };

            var events = new List<QuantizedEvent>();
            int eid = 1;
            int[] startRows = [0, 6, 12];
            int fillerVoices = numSids * 3 - 1;

            foreach (int r0 in startRows)
            {
                int r1 = r0 + 4;
                // Primary SidFont bass note on V3 (ch = 2)
                events.Add(new QuantizedEvent
                {
                    Id = eid++,
                    R0 = r0,
                    R1 = r1,
                    Pitch = 36,
                    Vel = 110,
                    Dyn = 0.95,
                    Prog = 33,
                    Progs = [33],
                    Trk = 1,
                    Prio = 10,
                    PrefCh = 2,
                    LockCh = numSids >= 2 ? 2 : null,
                    IsBassRole = true,
                    ForcedInst = 72,
                });

                // Occupy all remaining voices on the chip(s)
                for (int fi = 0; fi < fillerVoices; fi++)
                {
                    events.Add(new QuantizedEvent
                    {
                        Id = eid++,
                        R0 = r0,
                        R1 = r1,
                        Pitch = 60 + fi * 2,
                        Vel = 100,
                        Dyn = 0.90,
                        Prog = 40 + (fi % 8),
                        Progs = [40 + (fi % 8)],
                        Trk = 10 + fi,
                        Prio = 8,
                        PrefCh = fi == 0 ? 0 : (fi == 1 ? 1 : (int?)null),
                    });
                }

                // Simultaneous +12st accompaniment note on separate track so it gets dropped
                events.Add(new QuantizedEvent
                {
                    Id = eid++,
                    R0 = r0,
                    R1 = r1,
                    Pitch = 48,
                    Vel = 45,
                    Dyn = 0.35,
                    Prog = 81,
                    Progs = [81],
                    Trk = 99,
                    Prio = 1,
                    IsAccompaniment = true,
                });
            }

            var res = ChannelAllocator.AllocateChannels(
                events,
                totalRows: 18,
                autotune: false,
                secPerRow: 0.08,
                sidModel: "8580",
                barRows: 16,
                multispeed: 4,
                numSids: numSids,
                preseededInstruments: [sfBass],
                preseededWavetables: preseededWavetables);

            Assert.DoesNotContain(res.Instruments, ins => ins.Name.Contains("+8v", StringComparison.Ordinal));

            var usedBassInst = res.Instruments[72 - 1];
            Assert.True(usedBassInst.WtPtr >= 1 && usedBassInst.WtPtr <= res.Tables.WtL.Count);
            var visited = new HashSet<int>();
            int wtIdx = usedBassInst.WtPtr;
            while (wtIdx >= 1 && wtIdx <= res.Tables.WtL.Count && visited.Add(wtIdx))
            {
                byte lw = res.Tables.WtL[wtIdx - 1];
                byte rw = res.Tables.WtR[wtIdx - 1];
                if (lw == Gt2Constants.TableEndJump)
                    break;
                Assert.NotEqual((byte)0x0C, rw);
                wtIdx++;
            }

            Assert.Contains(res.ChRows, col => col.Any(row => row.Inst == 72));
        }

        AssertNoOctaveCloneForBass(numSids: 3);
        AssertNoOctaveCloneForBass(numSids: 1);
    }

    [Fact]
    public void ApplyExpressiveMidiTempos_DoesNotEmitLegacyMasterVolJitter_WithoutExplicitTimeline()
    {
        const int numCh = 9;
        const int totalRows = 32;
        var built = SidTables.BuildTablesAndInstruments(new List<List<int>>(), sidModel: "8580", multispeed: 4);

        var chRows = new TrackerRow[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray();
            for (int r = 0; r < totalRows; r += 4)
            {
                chRows[c][r] = new TrackerRow { Note = 0x80, Inst = 1 };
            }
        }

        var tempos = new List<(int Tick, int TempoUs)>
        {
            (0, 500000),
            (960, 545454),
            (1920, 461538),
        };

        var (_, tempoLog) = ChannelAllocator.ApplyExpressiveMidiTempos(
            chRows,
            tempos,
            minT: 0,
            grid: 120.0,
            division: 480,
            totalRows: totalRows,
            tables: built.Tables,
            multispeed: 4,
            instruments: built.Instruments);

        Assert.True(tempoLog.Count >= 2);
        for (int c = 0; c < numCh; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                Assert.NotEqual(Gt2Constants.CmdSetMasterVol, chRows[c][r].Cmd);
            }
        }
    }

    [Fact]
    public void Stage2Percussion_3Sid_UsesFreeSid3VoiceBeforeSpillingToMelodicSid2()
    {
        const int numCh = 9;
        const int totalRows = 16;
        const int barRows = 16;
        var built = SidTables.BuildTablesAndInstruments(new List<List<int>>(), sidModel: "8580", multispeed: 4);

        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray();
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
        }

        // Foreground melody active on SID2_V1 (ch = 3) and SID2_V2 (ch = 4)
        var mel1 = new QuantizedEvent { Id = 1, R0 = 0, R1 = 8, Pitch = 72, Vel = 100, Dyn = 0.90, Prog = 40, Trk = 1 };
        var mel2 = new QuantizedEvent { Id = 2, R0 = 0, R1 = 8, Pitch = 67, Vel = 95, Dyn = 0.85, Prog = 41, Trk = 2 };
        chRows[3][0] = new TrackerRow { Note = 0x9C, Inst = 1 };
        chRows[4][0] = new TrackerRow { Note = 0x97, Inst = 1 };
        for (int r = 0; r < 8; r++)
        {
            chActiveEv[3][r] = mel1;
            chActiveEv[4][r] = mel2;
        }

        // Simultaneous Kick + Snare + Closed HiHat on row 0; SID3_V1 (ch = 6) is completely free/silent.
        var percEvents = new List<QuantizedEvent>
        {
            new() { Id = 10, R0 = 0, R1 = 1, Pitch = 36, Vel = 115, Dyn = 1.0, Prog = GmPrograms.PercTimpani, RawDrumNote = 36, IsDrum = true },
            new() { Id = 11, R0 = 0, R1 = 1, Pitch = 38, Vel = 110, Dyn = 0.95, Prog = GmPrograms.PercSnare, RawDrumNote = 38, IsDrum = true },
            new() { Id = 12, R0 = 0, R1 = 1, Pitch = 42, Vel = 90, Dyn = 0.80, Prog = GmPrograms.PercShaker, RawDrumNote = 42, IsDrum = true },
        };

        var percPlacedMeta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        Stage2Percussion.MultiplexStage2Percussion(
            percEvents,
            totalRows,
            barRows,
            chRows,
            chActiveEv,
            chPitchAt,
            chR0At,
            chInstAt,
            built.Instruments,
            new Dictionary<int, int>(),
            percPlacedMeta: percPlacedMeta,
            tables: built.Tables,
            multispeed: 4);

        Assert.True(percPlacedMeta.ContainsKey((8, 0)), "Expected high-priority percussion on SID3_V3 (ch=8).");
        Assert.True(percPlacedMeta.ContainsKey((7, 0)), "Expected second percussion hit on SID3_V2 (ch=7).");
        Assert.True(percPlacedMeta.TryGetValue((6, 0), out var hhMeta), "Expected Closed HiHat on free SID3_V1 (ch=6).");
        Assert.Equal(GmPrograms.PercShaker, hhMeta.Prog);
        Assert.InRange(chRows[6][0].Note, Gt2Constants.NoteMin, Gt2Constants.NoteMax);

        Assert.Equal(Gt2Constants.NoteRest, chRows[5][0].Note);
        Assert.False(percPlacedMeta.ContainsKey((5, 0)));
    }

    [Fact]
    public void FilterSovereignty_PhraseDryTwinTracks_EnforcesConsistentDryAcrossEntirePhraseAndRestoresNextPhrase()
    {
        var tables = new SongTables();
        tables.FtL.AddRange([Gt2Constants.FilterLp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x82, 0x30, 0x00]); // Mask = 0x02 (ch 1)

        var instFiltered = new InstrumentDef
        {
            Id = 1,
            Name = "Filtered Lead",
            Ad = 0x04,
            Sr = 0xA4,
            WtPtr = 1,
            FtPtr = 1,
            IsPerNoteFilter = true,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var instDryTwin = new InstrumentDef
        {
            Id = 2,
            Name = "Dry Twin Lead",
            Ad = 0x04,
            Sr = 0xA4,
            WtPtr = 1,
            FtPtr = 0,
            IsPerNoteFilter = false,
            IsExplicitlyDryLayer = true,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var instruments = new List<InstrumentDef> { instFiltered, instDryTwin };

        const int totalRows = 32;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray();
            chActiveEv[c] = new QuantizedEvent?[totalRows];
        }

        int[] noteRows = [0, 4, 8, 12, 16, 20, 24, 28];
        int eid = 1;
        foreach (int r0 in noteRows)
        {
            var ev = new QuantizedEvent
            {
                Id = eid++,
                R0 = r0,
                R1 = r0 + 4,
                Pitch = 64 + (r0 % 7),
                Vel = 100,
                Dyn = 0.85,
                Prog = 80,
                Trk = 1,
            };
            // Row 16 uses legato (Inst == 0) to verify restoring back to filtered inst 1 at Phrase 1 start.
            byte rowInst = r0 == 16 ? (byte)0 : (byte)1;
            chRows[1][r0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 36), Inst = rowInst };
            for (int r = r0; r < r0 + 4; r++)
                chActiveEv[1][r] = ev;
        }

        var origInstFp = new Dictionary<int, int> { [1] = 1 };
        var dryTwins = new Dictionary<int, Stage3Fx.DryTwinFallback> { [1] = new(2, 0.40) };
        var phraseDryTwinTracksByChip = new Dictionary<(int ChipIdx, int SecId), HashSet<int>>
        {
            [(0, 0)] = [1], // Track 1 is DryTwin only in Phrase 0 (rows 0..15)
        };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows,
            chActiveEv,
            totalRows,
            instruments,
            tables,
            origInstFp,
            secFtMap: null,
            getSecIdFn: r => r < 16 ? 0 : 1,
            multispeed: 4,
            barRows: 16,
            dryTwinFallbacks: dryTwins,
            secPerRow: 0.08,
            chipIdx: 0,
            phraseDryTwinTracksByChip: phraseDryTwinTracksByChip);

        foreach (int r0 in new[] { 0, 4, 8, 12 })
        {
            Assert.Equal((byte)2, chRows[1][r0].Inst);
        }

        Assert.Equal((byte)1, chRows[1][16].Inst);
    }

    [Fact]
    public void FilterSovereignty_PostStage32Pass_ClearsRedundant0x0A_AndUntrapsDryDrumAfterFilteredDrum()
    {
        var tables = new SongTables();
        tables.FtL.AddRange([Gt2Constants.FilterLp, 0x00, Gt2Constants.TableEndJump]);
        tables.FtR.AddRange([0x84, 0x40, 0x00]); // Mask = 0x04 (V3 / lc = 2), steady cutoff 0x40

        var instFilteredDrum = new InstrumentDef
        {
            Id = 1,
            Name = "Filtered Drum",
            Ad = 0x04,
            Sr = 0x02,
            WtPtr = 1,
            FtPtr = 1,
            IsPerNoteFilter = true,
            IsAutotunedPerc = true,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var instDryDrum = new InstrumentDef
        {
            Id = 2,
            Name = "Dry Drum",
            Ad = 0x04,
            Sr = 0x02,
            WtPtr = 1,
            FtPtr = 0,
            IsPerNoteFilter = false,
            IsAutotunedPerc = true,
            IsExplicitlyDryLayer = true,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var instruments = new List<InstrumentDef> { instFilteredDrum, instDryDrum };

        const int totalRows = 8;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray();
            chActiveEv[c] = new QuantizedEvent?[totalRows];
        }

        // Row 0: V3 (lc = 2) triggers filtered per-note drum.
        var evFilt = new QuantizedEvent { Id = 1, R0 = 0, R1 = 1, Pitch = 48, Vel = 100, Dyn = 1.0, IsDrum = true };
        chRows[2][0] = new TrackerRow { Note = 0x80, Inst = 1 };
        chActiveEv[2][0] = evFilt;

        // Row 1: key-off on V3 + redundant 0x0A repeating identical non-sweeping FtPtr = 1.
        chRows[2][1] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        chRows[0][1] = new TrackerRow { Note = Gt2Constants.NoteRest, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 1 };

        // Row 4: explicitly dry drum on V3 with no other voice writing $D417.
        var evDry = new QuantizedEvent { Id = 2, R0 = 4, R1 = 5, Pitch = 52, Vel = 100, Dyn = 1.0, IsDrum = true };
        chRows[2][4] = new TrackerRow { Note = 0x84, Inst = 2 };
        chActiveEv[2][4] = evDry;

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows,
            chActiveEv,
            totalRows,
            instruments,
            tables,
            origInstFp: new Dictionary<int, int> { [1] = 1 },
            secFtMap: null,
            getSecIdFn: _ => 0,
            multispeed: 4,
            barRows: 16,
            secPerRow: 0.08);

        Assert.Equal(Gt2Constants.CmdNone, chRows[0][1].Cmd);
        Assert.Equal((byte)0, chRows[0][1].Data);

        int? row4FilterPtr = null;
        for (int c = 0; c < 3; c++)
        {
            if (chRows[c][4].Cmd == Gt2Constants.CmdSetFilterPtr)
            {
                row4FilterPtr = chRows[c][4].Data;
                break;
            }
        }
        Assert.NotNull(row4FilterPtr);
        Assert.InRange(row4FilterPtr.Value, 1, tables.FtR.Count);
        byte row4Mask = (byte)(tables.FtR[row4FilterPtr.Value - 1] & 0x07);
        Assert.Equal((byte)0, (byte)(row4Mask & 0x04));
    }

    [Fact]
    public void PhysicalAttackShortening_ShortensSlowAttackPadOn70msNote_RegardlessOfHighVelocity()
    {
        var synthStrings = new InstrumentDef
        {
            Id = 72,
            Name = "SynthStrings",
            Ad = 0x93, // BaseA = 9 (250ms), D = 3
            Sr = 0x8A, // BaseS = 8
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedMelodic = true,
            BaseProg = 50,
        };
        var preseededWavetables = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [72] = [(0x41, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };

        var ev = new QuantizedEvent
        {
            Id = 1,
            R0 = 0,
            R1 = 1,
            Pitch = 60,
            Vel = 115,
            Dyn = 0.90,
            Prog = 50,
            Progs = [50],
            Trk = 1,
            ForcedInst = 72,
        };

        var res = ChannelAllocator.AllocateChannels(
            [ev],
            totalRows: 4,
            autotune: false,
            secPerRow: 0.07,
            sidModel: "8580",
            barRows: 16,
            multispeed: 4,
            numSids: 1,
            preseededInstruments: [synthStrings],
            preseededWavetables: preseededWavetables);

        TrackerRow? hit = null;
        for (int c = 0; c < res.ChRows.Length; c++)
        {
            if (res.ChRows[c][0].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            {
                hit = res.ChRows[c][0];
                break;
            }
        }
        Assert.NotNull(hit);
        byte effAd = hit.Value.Cmd == Gt2Constants.CmdSetAd
            ? hit.Value.Data
            : res.Instruments[hit.Value.Inst - 1].Ad;
        int attackNibble = (effAd >> 4) & 0x0F;
        int decayNibble = effAd & 0x0F;
        Assert.InRange(attackNibble, 0, 4);
        Assert.Equal(3, decayNibble);
        // At Dyn=0.90 (scaledS=7 < BaseS=8), baking into an SR+AD clone must preserve both shortened attack and scaled sustain.
        Assert.NotEqual(Gt2Constants.CmdSetAd, hit.Value.Cmd);
        Assert.Equal((byte)0x7A, res.Instruments[hit.Value.Inst - 1].Sr);
    }

    [Fact]
    public unsafe void ComputeLayerSeamDistance_PenalizesZeroSustainPluckVsSustainedTone()
    {
        NativeSidGenome MakeTriGenome(byte ad, byte sr)
        {
            var g = new NativeSidGenome
            {
                Ad = ad,
                Sr = sr,
                GateTimer = Gt2Constants.DefaultGateTimer,
                FirstWave = Gt2Constants.FirstWaveTestGate,
                WtLen = 1,
                WtLoop = -1,
                PtInit = 0x0800,
                MaxGateSec = 1.0f,
                DurRows = 8,
            };
            g.WtWave[0] = 0x11;
            g.WtNote[0] = 0x00;
            return g;
        }

        NativeFilterSpec noFilter = default;
        // Identical waveform/filter (0x11, no filter) and shared Ad (0x05), differing only in Sr.
        var gPluck = MakeTriGenome(ad: 0x05, sr: 0x02);
        var gSust7 = MakeTriGenome(ad: 0x05, sr: 0x73);
        var gSust8 = MakeTriGenome(ad: 0x05, sr: 0x83);

        var layerPluck = SidFontLayer.FromNative(in gPluck, in noFilter, "8580");
        var layerSust7 = SidFontLayer.FromNative(in gSust7, in noFilter, "8580");
        var layerSust8 = SidFontLayer.FromNative(in gSust8, in noFilter, "8580");

        double pluckVsSustDist = FilterMaskAndCoherencePrimitives.ComputeLayerSeamDistance(layerPluck, layerSust7);
        double sustVsSustDist = FilterMaskAndCoherencePrimitives.ComputeLayerSeamDistance(layerSust7, layerSust8);

        Assert.True(pluckVsSustDist >= 0.25, $"Expected pluck vs sustained seam distance >= 0.25, got {pluckVsSustDist:F4}");
        Assert.True(pluckVsSustDist > sustVsSustDist, $"Expected pluck vs sustained ({pluckVsSustDist:F4}) > sustained vs sustained ({sustVsSustDist:F4})");
    }

    [Fact]
    public void Stage2Percussion_DryHfDrum_AvoidsLpFilteredPrimaryPercChip()
    {
        const int numCh = 9;
        const int totalRows = 16;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }

        var tables = new SongTables();
        // FT(1): LP filter on all 3 voices (0x90:07 00:20 FF:00) assigned to SID3 (chip 2).
        tables.FtL.Add(0x90); tables.FtR.Add(0x07);
        tables.FtL.Add(0x00); tables.FtR.Add(0x20);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var dryHiHat = new InstrumentDef
        {
            Id = 1,
            Name = "DryHiHat",
            Ad = 0x05,
            Sr = 0x02,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedPerc = true,
            FtPtr = 0,
        };
        var instruments = new List<InstrumentDef> { dryHiHat };
        var percEv = new QuantizedEvent
        {
            Id = 1,
            R0 = 0,
            R1 = 1,
            Pitch = 42,
            RawDrumNote = 42,
            Vel = 100,
            Dyn = 0.8,
            Prog = GmPrograms.PercShaker,
            Progs = [GmPrograms.PercShaker],
            IsDrum = true,
            ForcedInst = 1,
        };
        var secFtMapByChip = new Dictionary<int, Dictionary<int, int>>
        {
            [2] = new Dictionary<int, int> { [0] = 1 },
        };

        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
        }

        Stage2Percussion.MultiplexStage2Percussion(
            [percEv],
            totalRows,
            barRows: 16,
            chRows,
            chActiveEv,
            chPitchAt,
            chR0At,
            chInstAt,
            instruments,
            new Dictionary<int, int> { [1] = 0 },
            new Dictionary<string, LoudnessProfileEntry>(),
            percPlacedMeta: null,
            percInstMap: null,
            tables: tables,
            multispeed: 4,
            secFtMapByChip: secFtMapByChip,
            getSecIdFn: _ => 0,
            allowClassicFallback: false);

        // SID3 (ch 6,7,8) is LP-filtered; dry HF HiHat should pick an unfiltered channel on SID2/SID1.
        int placedCh = -1;
        for (int c = 0; c < numCh; c++)
        {
            if (chRows[c][0].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            {
                placedCh = c;
                break;
            }
        }
        Assert.InRange(placedCh, 0, 5);
    }

    [Fact]
    public void FilterSovereignty_PostStage32Pass_UpdatesExistingHigher0x0A_AndUsesMaskHoldForSweep()
    {
        const int totalRows = 8;
        var chRows = new TrackerRow[3][];
        var chActiveEv = new QuantizedEvent?[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }

        var tables = new SongTables();
        // FT(1): Sweeping LP filter on V1+V3 (0x90:25 00:10 08:02 FF:00)
        tables.FtL.Add(0x90); tables.FtR.Add(0x25);
        tables.FtL.Add(0x00); tables.FtR.Add(0x10);
        tables.FtL.Add(0x08); tables.FtR.Add(0x02);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var filtLead = new InstrumentDef
        {
            Id = 1,
            Name = "FiltSweepLead",
            Ad = 0x08,
            Sr = 0xC8,
            FtPtr = 1,
            IsPerNoteFilter = true,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var dryDrum = new InstrumentDef
        {
            Id = 2,
            Name = "DryDrum",
            Ad = 0x04,
            Sr = 0x02,
            FtPtr = 0,
            IsAutotunedPerc = true,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
        };
        var instruments = new List<InstrumentDef> { filtLead, dryDrum };

        // Row 0: V1 triggers sweeping filter (0x05 = V1+V3).
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        // Row 4: V3 triggers dry drum while V1 sustains, with an existing 0x0A on V3 (ch 2) pointing to FT(1).
        chRows[2][4] = new TrackerRow { Note = 0x6C, Inst = 2, Cmd = Gt2Constants.CmdSetFilterPtr, Data = 1 };

        Stage3Fx.ApplyStage3FilterSovereignty(
            chRows,
            chActiveEv,
            totalRows,
            instruments,
            tables,
            origInstFp: new Dictionary<int, int> { [1] = 1 },
            secFtMap: null,
            getSecIdFn: _ => 0,
            multispeed: 4,
            barRows: 16,
            secPerRow: 0.08);

        // Must update V3's existing 0x0A in-place (not emit a competing lower-channel 0x0A)
        Assert.Equal(Gt2Constants.CmdNone, chRows[0][4].Cmd);
        Assert.Equal(Gt2Constants.CmdNone, chRows[1][4].Cmd);
        Assert.Equal(Gt2Constants.CmdSetFilterPtr, chRows[2][4].Cmd);

        int fixFp = chRows[2][4].Data;
        Assert.InRange(fixFp, 2, tables.FtL.Count - 1);
        Assert.Equal((byte)0x90, tables.FtL[fixFp - 1]);
        // Mask keeps V1 (bit 0) and clears V3 (bit 2).
        Assert.Equal((byte)0x01, (byte)(tables.FtR[fixFp - 1] & 0x07));
        // Header-only mask-hold ends immediately (FF:00) so the live cutoff is NOT reset to Step 0.
        Assert.Equal(Gt2Constants.TableEndJump, tables.FtL[fixFp]);
    }

    [Fact]
    public void CalibrateTrackLoudness_SoloChipResidualMasterVol_Lowers8580OnlyWhenAdsrHitsFloor_AndHonorsNoMasterVolAnd6581()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([33, 48, 50, 87]);
        string sf2 = sf2Fixture.Path;

        var tables = new SongTables();
        // Simple sawtooth wavetable at WT(1)
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.WtL.Add(Gt2Constants.TableEndJump); tables.WtR.Add(0x00);

        var bassInst = new InstrumentDef { Id = 1, Name = "Bass", Ad = 0x0A, Sr = 0xC8, WtPtr = 1, BaseProg = 33 };
        var quietPad = new InstrumentDef { Id = 2, Name = "QuietPad", Ad = 0x93, Sr = 0x1A, WtPtr = 1, BaseProg = 50 }; // BaseS=1, BaseD=3 floor
        var loudLead = new InstrumentDef { Id = 3, Name = "LoudLead", Ad = 0x0A, Sr = 0xC8, WtPtr = 1, BaseProg = 87 };
        var instruments = new List<InstrumentDef> { bassInst, quietPad, loudLead };

        // Quiet pad + quiet string ensemble share chip 1 during rows 16..48 while loudLead plays before (0..16) and after (48..64).
        var quietEns = new InstrumentDef { Id = 4, Name = "QuietEns", Ad = 0x54, Sr = 0x19, WtPtr = 1, BaseProg = 48 };
        instruments.Add(quietEns);
        var evLeadBefore = new QuantizedEvent { Id = 1, R0 = 0, R1 = 16, Pitch = 72, Vel = 127, Cc7 = 100, Cc11 = 127, Dyn = 0.9, Prog = 87, Progs = [87], Trk = 1 };
        var evPadSolo = new QuantizedEvent { Id = 2, R0 = 16, R1 = 48, Pitch = 59, Vel = 127, Cc7 = 25, Cc11 = 127, Dyn = 0.9, Prog = 50, Progs = [50], Trk = 2 };
        var evEnsCo = new QuantizedEvent { Id = 4, R0 = 16, R1 = 48, Pitch = 55, Vel = 96, Cc7 = 35, Cc11 = 127, Dyn = 0.5, Prog = 48, Progs = [48], Trk = 3 };
        var evLeadAfter = new QuantizedEvent { Id = 3, R0 = 48, R1 = 64, Pitch = 72, Vel = 127, Cc7 = 100, Cc11 = 127, Dyn = 0.9, Prog = 87, Progs = [87], Trk = 1 };
        // Short 2-row quiet overhang on chip 0 (below barRows=16) must NOT trigger rapid $D418 jitter.
        var quietPadChip0 = new InstrumentDef { Id = 5, Name = "QuietPadChip0", Ad = 0x93, Sr = 0x1A, WtPtr = 1, BaseProg = 50 };
        instruments.Add(quietPadChip0);
        var evBassTail = new QuantizedEvent { Id = 5, R0 = 0, R1 = 62, Pitch = 36, Vel = 127, Cc7 = 100, Cc11 = 127, Dyn = 0.9, Prog = 33, Progs = [33], Trk = 0 };
        var evShortOverhang = new QuantizedEvent { Id = 6, R0 = 62, R1 = 64, Pitch = 59, Vel = 127, Cc7 = 25, Cc11 = 127, Dyn = 0.9, Prog = 50, Progs = [50], Trk = 4 };

        var evInstMap = new Dictionary<int, int> { [1] = 3, [2] = 2, [3] = 3, [4] = 4, [5] = 1, [6] = 5 };
        var instToChip = new Dictionary<int, int> { [1] = 0, [2] = 1, [3] = 1, [4] = 1, [5] = 0 };
        var melEvents = new[] { evBassTail, evShortOverhang, evLeadBefore, evPadSolo, evEnsCo, evLeadAfter };

        // 1. 8580 with allowMasterVol=true -> lowers chip 1 at row 16, restores to 15 at row 48,
        //    and ignores the 2-row quiet overhang on chip 0.
        var mvOut8580 = new Dictionary<(int ChipIdx, int Row), byte>();
        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            sf2, melEvents, percEvents: null, secPerRow: 0.07, multispeed: 4,
            chipModels: ["8580", "8580"], evInstMap,
            instruments.Select(i => i.Clone()).ToList(), tables,
            instToChip: instToChip, allowMasterVol: true, residualMasterVolOut: mvOut8580, barRows: 16);

        Assert.True(mvOut8580.TryGetValue((1, 16), out byte droppedVol), "Expected chip 1 $D418 drop at solo pad start row 16.");
        Assert.InRange(droppedVol, (byte)1, (byte)14);
        Assert.True(mvOut8580.TryGetValue((1, 48), out byte restoredVol), "Expected chip 1 $D418 restore at row 48 when lead resumes.");
        Assert.Equal((byte)15, restoredVol);
        Assert.DoesNotContain(mvOut8580.Keys, k => k.ChipIdx == 0);

        // 1a. Pre-existing higher entry strictly inside (16, 48) must be removed so $D418 never jumps back up mid-phrase,
        //     while row 48 still restores to the immutable pre-Pass-3 baseline (14).
        var mvOutMidSpan = new Dictionary<(int ChipIdx, int Row), byte>
        {
            [(1, 32)] = 14,
        };
        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            sf2, melEvents, percEvents: null, secPerRow: 0.07, multispeed: 4,
            chipModels: ["8580", "8580"], evInstMap,
            instruments.Select(i => i.Clone()).ToList(), tables,
            instToChip: instToChip, chipMasterVolTimeline: mvOutMidSpan, allowMasterVol: true, residualMasterVolOut: mvOutMidSpan, barRows: 16);
        Assert.True(mvOutMidSpan.TryGetValue((1, 16), out byte midSpanDropVol));
        Assert.InRange(midSpanDropVol, (byte)1, (byte)13);
        Assert.False(mvOutMidSpan.ContainsKey((1, 32)), "Pre-existing higher mid-span entry at row 32 must be removed when superseded by a deeper phrase drop.");
        Assert.True(mvOutMidSpan.TryGetValue((1, 48), out byte midSpanRestoredVol));
        Assert.Equal((byte)14, midSpanRestoredVol);

        // 1b. Non-dominant loud instrument event on a quiet track must block $D418 drop during its overlap.
        var evMixedLoudOnQuietTrack = new QuantizedEvent { Id = 7, R0 = 16, R1 = 48, Pitch = 72, Vel = 127, Cc7 = 100, Cc11 = 127, Dyn = 0.9, Prog = 87, Progs = [87], Trk = 2 };
        var evInstMapMixed = new Dictionary<int, int>(evInstMap) { [7] = 3 };
        var mvOutMixed = new Dictionary<(int ChipIdx, int Row), byte>();
        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            sf2, [.. melEvents, evMixedLoudOnQuietTrack], percEvents: null, secPerRow: 0.07, multispeed: 4,
            chipModels: ["8580", "8580"], evInstMapMixed,
            instruments.Select(i => i.Clone()).ToList(), tables,
            instToChip: instToChip, allowMasterVol: true, residualMasterVolOut: mvOutMixed, barRows: 16);
        Assert.DoesNotContain(mvOutMixed.Keys, k => k.ChipIdx == 1 && k.Row == 16);

        // 2. allowMasterVol=false -> no entries emitted.
        var mvOutDisabled = new Dictionary<(int ChipIdx, int Row), byte>();
        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            sf2, melEvents, percEvents: null, secPerRow: 0.07, multispeed: 4,
            chipModels: ["8580", "8580"], evInstMap,
            instruments.Select(i => i.Clone()).ToList(), tables,
            instToChip: instToChip, allowMasterVol: false, residualMasterVolOut: mvOutDisabled, barRows: 16);
        Assert.Empty(mvOutDisabled);

        // 3. 6581 on chip 1 -> never emit $D418 changes on 6581.
        var mvOut6581 = new Dictionary<(int ChipIdx, int Row), byte>();
        SidFontPostOptimizer.CalibrateTrackLoudnessAgainstSf2(
            sf2, melEvents, percEvents: null, secPerRow: 0.07, multispeed: 4,
            chipModels: ["8580", "6581"], evInstMap,
            instruments.Select(i => i.Clone()).ToList(), tables,
            instToChip: instToChip, allowMasterVol: true, residualMasterVolOut: mvOut6581, barRows: 16);
        Assert.Empty(mvOut6581);
    }

    [Fact]
    public void Stage2Percussion_3Sid_MultiBarHiHat_SurvivesKickTailAndCymbalMasking()
    {
        const int numCh = 9;
        const int totalRows = 32;
        const int barRows = 8;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }

        // Fill melodic channels 0..6 so only SID3 ch7 & ch8 are available for percussion.
        for (int c = 0; c <= 6; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                chRows[c][r] = new TrackerRow { Note = 0x70, Inst = 1 };
                chActiveEv[c][r] = new QuantizedEvent { Id = 1000 + c * 100 + r, R0 = r, R1 = r + 1, Pitch = 60, Vel = 90, Dyn = 0.7, Prog = 26, Progs = [26] };
            }
        }

        var tables = new SongTables();
        tables.FtL.Add(0xE0); tables.FtR.Add(0x14);
        tables.FtL.Add(0x00); tables.FtR.Add(0xEE);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Mel", Ad = 0x09, Sr = 0x80, FirstWave = Gt2Constants.FirstWaveTestGate },
            new() { Id = 2, Name = "Kick", Ad = 0x08, Sr = 0x05, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
            new() { Id = 3, Name = "Snare", Ad = 0x06, Sr = 0x19, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
            new() { Id = 4, Name = "Crash", Ad = 0x0A, Sr = 0x8B, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
            new() { Id = 5, Name = "PdHat", Ad = 0x07, Sr = 0x01, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true, IsPerNoteFilter = true, FtPtr = 1 },
            new() { Id = 6, Name = "ClHat", Ad = 0x08, Sr = 0x06, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
        };

        var percEvents = new List<QuantizedEvent>();
        int nextId = 1;
        for (int b = 0; b < 4; b++)
        {
            int r0 = b * barRows;
            // Beat 1: Crash + Kick + ClHat; Beat 2: PdHat on Kick tail; Offbeat: Snare + ClHat; Beat 3: PdHat + Kick; Beat 4: PdHat
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0, R1 = r0 + 1, Pitch = 60, RawDrumNote = 57, Vel = 85, Dyn = 0.7, Prog = GmPrograms.PercCymbal, Progs = [GmPrograms.PercCymbal], IsDrum = true, ForcedInst = 4 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0, R1 = r0 + 1, Pitch = 36, RawDrumNote = 36, Vel = 100, Dyn = 0.85, Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani], IsDrum = true, ForcedInst = 2 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0, R1 = r0 + 1, Pitch = 60, RawDrumNote = 42, Vel = 80, Dyn = 0.65, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 6 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 1, R1 = r0 + 2, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 5 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 2, R1 = r0 + 3, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 5 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 3, R1 = r0 + 4, Pitch = 48, RawDrumNote = 40, Vel = 85, Dyn = 0.7, Prog = GmPrograms.PercSnare, Progs = [GmPrograms.PercSnare], IsDrum = true, ForcedInst = 3 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 3, R1 = r0 + 4, Pitch = 60, RawDrumNote = 42, Vel = 80, Dyn = 0.65, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 6 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 4, R1 = r0 + 5, Pitch = 36, RawDrumNote = 36, Vel = 75, Dyn = 0.6, Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani], IsDrum = true, ForcedInst = 2 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 4, R1 = r0 + 5, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 5 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 5, R1 = r0 + 6, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 5 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 6, R1 = r0 + 7, Pitch = 48, RawDrumNote = 40, Vel = 85, Dyn = 0.7, Prog = GmPrograms.PercSnare, Progs = [GmPrograms.PercSnare], IsDrum = true, ForcedInst = 3 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 6, R1 = r0 + 7, Pitch = 60, RawDrumNote = 42, Vel = 80, Dyn = 0.65, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 6 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 7, R1 = r0 + 8, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 5 });
        }

        var meta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows, chRows, chActiveEv, chPitchAt, chR0At, chInstAt,
            instruments, new Dictionary<int, int> { [1] = 0, [2] = 0, [3] = 0, [4] = 0, [5] = 0, [6] = 0 },
            new Dictionary<string, LoudnessProfileEntry>(), meta, percInstMap: null, tables: tables,
            multispeed: 4, secFtMapByChip: null, getSecIdFn: _ => 0, allowClassicFallback: false);

        int pdCount = 0;
        int clCount = 0;
        int kickCount = 0;
        int snareCount = 0;
        int crashCount = 0;
        for (int c = 7; c <= 8; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                if (chRows[c][r].Note >= 0x60 && chRows[c][r].Note <= 0xBC)
                {
                    if (chRows[c][r].Inst == 5) pdCount++;
                    else if (chRows[c][r].Inst == 6) clCount++;
                    else if (chRows[c][r].Inst == 2) kickCount++;
                    else if (chRows[c][r].Inst == 3) snareCount++;
                    else if (chRows[c][r].Inst == 4)
                    {
                        crashCount++;
                        Assert.Equal(Gt2Constants.NoteRest, chRows[c][r + 1].Note);
                    }
                }
            }
        }
        Assert.Equal(8, kickCount);
        Assert.Equal(8, snareCount);
        Assert.Equal(4, crashCount);
        Assert.Equal(20, pdCount);
        Assert.Equal(8, clCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stage2Percussion_PerNoteFilterHat_StaysOnPrimaryPercChip_WhenSid1ChannelIsFree(bool groovePhrase)
    {
        const int numCh = 9;
        const int barRows = 8;
        int numBars = groovePhrase ? 4 : 1;
        int totalRows = barRows * numBars;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }

        // Leave ch5 (SID1) completely free; fill ch0..4 and ch6 (SID2 ch7 & ch8 available for percussion).
        foreach (int c in new[] { 0, 1, 2, 3, 4, 6 })
        {
            for (int r = 0; r < totalRows; r++)
            {
                chRows[c][r] = new TrackerRow { Note = 0x70, Inst = 1 };
                chActiveEv[c][r] = new QuantizedEvent { Id = 1000 + c * 100 + r, R0 = r, R1 = r + 1, Pitch = 60, Vel = 90, Dyn = 0.7, Prog = 26, Progs = [26] };
            }
        }

        var tables = new SongTables();
        tables.FtL.Add(0xE0); tables.FtR.Add(0x14);
        tables.FtL.Add(0x00); tables.FtR.Add(0xEE);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Mel", Ad = 0x09, Sr = 0x80, FirstWave = Gt2Constants.FirstWaveTestGate },
            new() { Id = 2, Name = "Kick", Ad = 0x08, Sr = 0x05, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
            new() { Id = 3, Name = "PdHat", Ad = 0x07, Sr = 0x01, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true, IsPerNoteFilter = true, FtPtr = 1 },
        };

        var percEvents = new List<QuantizedEvent>();
        int nextId = 1;
        for (int b = 0; b < numBars; b++)
        {
            int r0 = b * barRows;
            // Fill BOTH SID2 ch7 & ch8 tails at row r0+1 with Kick (pDur=2) so PdHat faces occupied SID2 tails vs free SID1 ch5!
            // In !groovePhrase (1 bar, 1 PdHat event), phTotalHits for the PdHat stream is 1 (< 3), exercising !isGroovePhrase.
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0, R1 = r0 + 1, Pitch = 36, RawDrumNote = 36, Vel = 100, Dyn = 0.85, Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani], IsDrum = true, ForcedInst = 2 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0, R1 = r0 + 1, Pitch = 36, RawDrumNote = 36, Vel = 95, Dyn = 0.80, Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani], IsDrum = true, ForcedInst = 2 });
            percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 1, R1 = r0 + 2, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 3 });
            if (groovePhrase)
            {
                percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 3, R1 = r0 + 4, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 3 });
                percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + 5, R1 = r0 + 6, Pitch = 60, RawDrumNote = 44, Vel = 70, Dyn = 0.55, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 3 });
            }
        }

        var meta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows, chRows, chActiveEv, chPitchAt, chR0At, chInstAt,
            instruments, new Dictionary<int, int> { [1] = 0, [2] = 0, [3] = 0 },
            new Dictionary<string, LoudnessProfileEntry>(), meta, percInstMap: null, tables: tables,
            multispeed: 4, secFtMapByChip: null, getSecIdFn: _ => 0, allowClassicFallback: false);

        int pdOnSid1 = 0;
        int pdOnSid2 = 0;
        for (int r = 0; r < totalRows; r++)
        {
            if (chRows[5][r].Inst == 3 && chRows[5][r].Note is >= 0x60 and <= 0xBC)
                pdOnSid1++;
            for (int c = 7; c <= 8; c++)
            {
                if (chRows[c][r].Inst == 3 && chRows[c][r].Note is >= 0x60 and <= 0xBC)
                    pdOnSid2++;
            }
        }
        Assert.Equal(0, pdOnSid1);
        Assert.Equal(groovePhrase ? numBars * 3 : 1, pdOnSid2);
    }

    [Fact]
    public void NormalizeAndQuantizeTracks_DoesNotFoldDistinctMelodyIntoPolyphonicChordTrack()
    {
        const int ppq = 480;
        const int step = 120;
        var guitarTrack = new List<MidiNoteRaw>();
        int[] chordPitches = [48, 55, 60, 63, 67]; // 5-note strum covering C4, Eb4, G4
        for (int r = 0; r < 32; r++)
        {
            int t0 = r * step;
            foreach (int p in chordPitches)
                guitarTrack.Add(new MidiNoteRaw(t0, step, p, 85, 26, Cc7: 60, Cc11: 127, Cc1: 0, PitchBend: 0));
        }

        // Fill > 9 simultaneous voices so needCrossInstOctFold is true.
        var padTrackA = new List<MidiNoteRaw>();
        var padTrackB = new List<MidiNoteRaw>();
        for (int p = 52; p <= 56; p++)
            padTrackA.Add(new MidiNoteRaw(0, 32 * step, p, 70, 48, Cc7: 50, Cc11: 127, Cc1: 0, PitchBend: 0));
        for (int p = 57; p <= 59; p++)
            padTrackB.Add(new MidiNoteRaw(0, 32 * step, p, 70, 50, Cc7: 50, Cc11: 127, Cc1: 0, PitchBend: 0));

        // High monophonic melody (Ocarina, prog 79) 24 semitones above the guitar chord tones.
        var ocarinaTrack = new List<MidiNoteRaw>();
        int[] melPitches = [84, 87, 91, 89, 87, 86, 89, 87, 86, 84, 87, 86, 84];
        for (int i = 0; i < melPitches.Length; i++)
            ocarinaTrack.Add(new MidiNoteRaw((16 + i) * step, step, melPitches[i], 127, 79, Cc7: 80, Cc11: 127, Cc1: 0, PitchBend: 0));

        var (events, _, _) = MidiParser.NormalizeAndQuantizeTracks(
            [guitarTrack, padTrackA, padTrackB, ocarinaTrack],
            grid: step,
            division: ppq,
            tempos: [(0, 566037)],
            multispeed: 4,
            numSids: 3);

        var ocEvents = events.Where(e => e.Prog == 79).OrderBy(e => e.R0).ToList();
        Assert.Equal(melPitches.Length, ocEvents.Count);
        Assert.Equal(melPitches, ocEvents.Select(e => e.Pitch).ToArray());
    }

    [Fact]
    public void Stage2Percussion_DensePhrase_PrefersUniformOffBeatThinningOverDroppingWholePhrase()
    {
        // 3-SID song where ch0..ch7 are occupied by melody so only ch8 is free for drums.
        // Kick/Snare occupy every even 8th-note beat (0,2,4,6), leaving off-beats (1,3,5,7)
        // free on 100% of bars. Full 8th-note Pedal Hi-Hat scores 50% (< 70% continuity), so
        // phrase-uniform off-beat thinning should keep 100% of bars playing the off-beats cleanly.
        const int numCh = 9;
        const int numBars = 6;
        const int barRows = 8;
        const int totalRows = numBars * barRows;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }
        for (int c = 0; c <= 7; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                chRows[c][r] = new TrackerRow { Note = 0x70, Inst = 1 };
                chActiveEv[c][r] = new QuantizedEvent { Id = 2000 + c * 100 + r, R0 = r, R1 = r + 1, Pitch = 60, Vel = 90, Dyn = 0.7, Prog = 26, Progs = [26] };
            }
        }

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Mel", Ad = 0x09, Sr = 0x80, FirstWave = Gt2Constants.FirstWaveTestGate },
            new() { Id = 2, Name = "Kick", Ad = 0x08, Sr = 0x05, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
            new() { Id = 3, Name = "PdHat", Ad = 0x07, Sr = 0x01, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
        };

        var percEvents = new List<QuantizedEvent>();
        int nextId = 1;
        for (int b = 0; b < numBars; b++)
        {
            int r0 = b * barRows;
            for (int ph = 0; ph < barRows; ph++)
            {
                if (ph % 2 == 0)
                    percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + ph, R1 = r0 + ph + 1, Pitch = 36, RawDrumNote = 36, Vel = 100, Dyn = 0.85, Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani], IsDrum = true, ForcedInst = 2 });
                percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + ph, R1 = r0 + ph + 1, Pitch = 60, RawDrumNote = 44, Vel = 80, Dyn = 0.6, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 3 });
            }
        }

        var meta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows, chRows, chActiveEv, chPitchAt, chR0At, chInstAt,
            instruments, new Dictionary<int, int> { [1] = 0, [2] = 0, [3] = 0 },
            new Dictionary<string, LoudnessProfileEntry>(), meta, percInstMap: null, tables: null,
            multispeed: 4, secFtMapByChip: null, getSecIdFn: _ => 0, allowClassicFallback: false);

        int[] hatPerBar = new int[numBars];
        for (int r = 0; r < totalRows; r++)
        {
            if (chRows[8][r].Inst == 3 && chRows[8][r].Note is >= 0x60 and <= 0xBC)
            {
                Assert.Equal(1, (r % barRows) % 2); // uniformly off-beats only
                hatPerBar[r / barRows]++;
            }
        }
        Assert.All(hatPerBar, count => Assert.Equal(4, count)); // zero missing bars!
    }

    [Fact]
    public void Stage2Percussion_ShiftedOffBeatGroove_DetectsStrideFromPhaseDifferences()
    {
        // Shifted 8th-note groove on phases {1,3,5,7}: old Gcd(activePhases) gave 1 instead of 2!
        // Kick collides on phases {1,5}, leaving {3,7} free on 100% of bars.
        const int numCh = 9;
        const int numBars = 6;
        const int barRows = 8;
        const int totalRows = numBars * barRows;
        var chRows = new TrackerRow[numCh][];
        var chActiveEv = new QuantizedEvent?[numCh][];
        var chPitchAt = new int[numCh][];
        var chR0At = new int[numCh][];
        var chInstAt = new int[numCh][];
        for (int c = 0; c < numCh; c++)
        {
            chRows[c] = new TrackerRow[totalRows];
            chActiveEv[c] = new QuantizedEvent?[totalRows];
            chPitchAt[c] = new int[totalRows];
            chR0At[c] = new int[totalRows];
            chInstAt[c] = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };
        }
        for (int c = 0; c <= 7; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                chRows[c][r] = new TrackerRow { Note = 0x70, Inst = 1 };
                chActiveEv[c][r] = new QuantizedEvent { Id = 3000 + c * 100 + r, R0 = r, R1 = r + 1, Pitch = 60, Vel = 90, Dyn = 0.7, Prog = 26, Progs = [26] };
            }
        }

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Mel", Ad = 0x09, Sr = 0x80, FirstWave = Gt2Constants.FirstWaveTestGate },
            new() { Id = 2, Name = "Kick", Ad = 0x08, Sr = 0x05, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
            new() { Id = 3, Name = "PdHat", Ad = 0x07, Sr = 0x01, FirstWave = Gt2Constants.FirstWaveTestGate, IsAutotunedPerc = true },
        };

        var percEvents = new List<QuantizedEvent>();
        int nextId = 1;
        for (int b = 0; b < numBars; b++)
        {
            int r0 = b * barRows;
            foreach (int ph in new[] { 1, 3, 5, 7 })
            {
                if (ph is 1 or 5)
                    percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + ph, R1 = r0 + ph + 1, Pitch = 36, RawDrumNote = 36, Vel = 100, Dyn = 0.85, Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani], IsDrum = true, ForcedInst = 2 });
                percEvents.Add(new QuantizedEvent { Id = nextId++, R0 = r0 + ph, R1 = r0 + ph + 1, Pitch = 60, RawDrumNote = 44, Vel = 80, Dyn = 0.6, Prog = GmPrograms.PercShaker, Progs = [GmPrograms.PercShaker], IsDrum = true, ForcedInst = 3 });
            }
        }

        var meta = new Dictionary<(int Ch, int Row), PercPlacedMeta>();
        Stage2Percussion.MultiplexStage2Percussion(
            percEvents, totalRows, barRows, chRows, chActiveEv, chPitchAt, chR0At, chInstAt,
            instruments, new Dictionary<int, int> { [1] = 0, [2] = 0, [3] = 0 },
            new Dictionary<string, LoudnessProfileEntry>(), meta, percInstMap: null, tables: null,
            multispeed: 4, secFtMapByChip: null, getSecIdFn: _ => 0, allowClassicFallback: false);

        int[] hatPerBar = new int[numBars];
        for (int r = 0; r < totalRows; r++)
        {
            if (chRows[8][r].Inst == 3 && chRows[8][r].Note is >= 0x60 and <= 0xBC)
            {
                Assert.True((r % barRows) is 3 or 7);
                hatPerBar[r / barRows]++;
            }
        }
        Assert.All(hatPerBar, count => Assert.Equal(2, count));
    }

    [Fact]
    public void EnforceChipZeroFilterConflicts_ProtectsSustainingAndTonePortaMelodicVoices()
    {
        var tables = new SongTables();
        // FT 1: LP (0x90) mask=0x01 (ch0), cutoff 0x40
        tables.FtL.Add(0x90); tables.FtR.Add(0x11);
        tables.FtL.Add(0x00); tables.FtR.Add(0x40);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);
        // FT 4: HP (0xC0) mask=0x02 (ch1), cutoff 0xC0
        tables.FtL.Add(0xC0); tables.FtR.Add(0x12);
        tables.FtL.Add(0x00); tables.FtR.Add(0xC0);
        tables.FtL.Add(Gt2Constants.TableEndJump); tables.FtR.Add(0x00);

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "MelLP", Ad = 0x09, Sr = 0xA0, FirstWave = Gt2Constants.FirstWaveTestGate, FtPtr = 1 },
            new() { Id = 2, Name = "DrumHP", Ad = 0x06, Sr = 0x00, FirstWave = Gt2Constants.FirstWaveTestGate, FtPtr = 4, IsAutotunedPerc = true },
            new() { Id = 3, Name = "DrumDry", Ad = 0x06, Sr = 0x00, FirstWave = Gt2Constants.FirstWaveTestGate, FtPtr = 0, IsAutotunedPerc = true },
            new() { Id = 4, Name = "MelHP", Ad = 0x08, Sr = 0x90, FirstWave = Gt2Constants.FirstWaveTestGate, FtPtr = 4 },
            new() { Id = 5, Name = "MelDry", Ad = 0x08, Sr = 0x90, FirstWave = Gt2Constants.FirstWaveTestGate, FtPtr = 0 },
        };

        var dryMap = new Dictionary<int, Stage3Fx.DryTwinFallback>
        {
            [2] = new Stage3Fx.DryTwinFallback(DryInstId: 3, FilterDeprivationCost: 0.1),
            [4] = new Stage3Fx.DryTwinFallback(DryInstId: 5, FilterDeprivationCost: 0.1),
        };

        TrackerRow[][] chRows = [new TrackerRow[6], new TrackerRow[6], new TrackerRow[6]];
        for (int c = 0; c < 3; c++)
            for (int r = 0; r < 6; r++)
                chRows[c][r] = new TrackerRow { Note = Gt2Constants.NoteRest };

        // Row 0: melodic LP starts sustaining on ch0.
        chRows[0][0] = new TrackerRow { Note = 0x70, Inst = 1 };
        // Row 2: ch0 has TonePorta (0x03) keeping sustain alive while percussive HP drum triggers on ch1.
        chRows[0][2] = new TrackerRow { Note = 0x72, Cmd = Gt2Constants.CmdTonePorta, Data = 0x10 };
        chRows[1][2] = new TrackerRow { Note = 0x74, Inst = 2 };
        // Row 4: incompatible melodic HP with dry twin triggers on ch1 while ch0 still sustains.
        chRows[1][4] = new TrackerRow { Note = 0x76, Inst = 4 };

        Stage3Fx.EnforceChipZeroFilterConflicts(chRows, 6, instruments, tables, (0, 1, 2), dryMap);

        // Both conflicting intruders must degrade to their dry twins instead of hijacking ch0's sustaining LP filter.
        Assert.Equal(3, chRows[1][2].Inst);
        Assert.Equal(5, chRows[1][4].Inst);
    }
}
