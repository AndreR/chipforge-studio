using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ChipForge.Core;

namespace ChipForge.Tests;

public sealed class Stage7PitchBendAndPortamentoTests
{
    private static string WriteTempSmf(byte[] trackBody, int division = 480)
    {
        var bytes = new List<byte>();
        bytes.AddRange("MThd"u8.ToArray());
        bytes.AddRange([0x00, 0x00, 0x00, 0x06]);
        bytes.AddRange([0x00, 0x00, 0x00, 0x01]);
        bytes.Add((byte)((division >> 8) & 0xFF));
        bytes.Add((byte)(division & 0xFF));
        bytes.AddRange("MTrk"u8.ToArray());
        int len = trackBody.Length;
        bytes.Add((byte)((len >> 24) & 0xFF));
        bytes.Add((byte)((len >> 16) & 0xFF));
        bytes.Add((byte)((len >> 8) & 0xFF));
        bytes.Add((byte)(len & 0xFF));
        bytes.AddRange(trackBody);
        string path = Path.Combine(Path.GetTempPath(), $"cf_s7_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    private static void AddVlq(List<byte> buf, int val)
    {
        var stack = new Stack<byte>();
        stack.Push((byte)(val & 0x7F));
        val >>= 7;
        while (val > 0)
        {
            stack.Push((byte)((val & 0x7F) | 0x80));
            val >>= 7;
        }
        buf.AddRange(stack);
    }

    [Fact]
    public void SmfReader_ParsesRpnBendRange_FullPitchBendCurve_AndPortamentoCcs()
    {
        var trk = new List<byte>();
        // Set RPN 0,0 -> bend range = ±12 semitones on ch 0
        AddVlq(trk, 0); trk.AddRange([0xB0, 101, 0]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 100, 0]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 6, 12]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 38, 0]);
        // Enable Portamento (CC65=100, CC5=18) on ch 0
        AddVlq(trk, 0); trk.AddRange([0xB0, 65, 100]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 5, 18]);
        // Program 87 (Lead 8)
        AddVlq(trk, 0); trk.AddRange([0xC0, 87]);
        // Note C5 (72) for 960 ticks
        AddVlq(trk, 0); trk.AddRange([0x90, 72, 100]);
        // Pitch bend down to -4096 (-6 semitones at ±12 st range!) at tick 480
        AddVlq(trk, 480); trk.AddRange([0xE0, 0x00, 0x20]); // val = 4096 -> -4096
        // Return to 0 at tick 720
        AddVlq(trk, 240); trk.AddRange([0xE0, 0x00, 0x40]); // val = 8192 -> 0
        // Note off at tick 960
        AddVlq(trk, 240); trk.AddRange([0x80, 72, 0]);
        // Reset All Controllers (CC121) -> clears CC65
        AddVlq(trk, 0); trk.AddRange([0xB0, 121, 0]);
        // Second note D5 (74) must have PortamentoTime == 0
        AddVlq(trk, 0); trk.AddRange([0x90, 74, 100]);
        AddVlq(trk, 480); trk.AddRange([0x80, 74, 0]);
        // End of track
        AddVlq(trk, 0); trk.AddRange([0xFF, 0x2F, 0x00]);

        string path = WriteTempSmf(trk.ToArray());
        try
        {
            var parsed = MidiParser.ParseMidiFull(path);
            Assert.Single(parsed.Tracks);
            Assert.Equal(2, parsed.Tracks[0].Count);

            var n0 = parsed.Tracks[0][0];
            Assert.Equal(18, n0.PortamentoTime);
            Assert.Equal(-1, n0.PitchBend);
            Assert.NotNull(n0.PitchBendCurve);
            Assert.Contains(n0.PitchBendCurve!, p => p.DeltaTick == 480 && Math.Abs(p.Semitones - (-6.0)) < 0.05);
            Assert.Contains(n0.PitchBendCurve!, p => p.DeltaTick == 720 && Math.Abs(p.Semitones) < 0.05);

            var n1 = parsed.Tracks[0][1];
            Assert.Equal(0, n1.PortamentoTime);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ChannelAllocator_EmitsInNotePitchBendDownAndReturnOnMultiSidChord_IgnoringKeywords()
    {
        // Two-note synth lead chord (GM 87, BaseS = 4) forced to chip 1 (ch 3 & ch 4) — NO medieval keyword, NOT ch0/ch1!
        var leadInst = new InstrumentDef
        {
            Id = 1,
            Name = "SF Lead 8",
            Ad = 0x09,
            Sr = 0x48, // BaseS = 4 (< 8!)
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedMelodic = true,
            BaseProg = 87,
            SidFontEntryId = "gm:087",
        };
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x21, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        var pbCurve = new List<PitchBendRowPoint>
        {
            new(0.0, 0.0),
            new(4.0, 0.0),
            new(8.0, -1.0),
            new(10.0, 0.0),
        };
        var events = new List<QuantizedEvent>
        {
            new()
            {
                Id = 1, R0 = 0, R1 = 12, Pitch = 77, Vel = 110, Dyn = 0.85, Prog = 87, Progs = [87],
                Trk = 0, Prio = 10, PrefCh = 3, LockCh = 3, ForcedInst = 1, Pb = -1, PbCurve = pbCurve,
            },
            new()
            {
                Id = 2, R0 = 0, R1 = 12, Pitch = 80, Vel = 110, Dyn = 0.85, Prog = 87, Progs = [87],
                Trk = 0, Prio = 10, PrefCh = 4, LockCh = 4, ForcedInst = 1, Pb = -1, PbCurve = pbCurve,
            },
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 16, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [leadInst],
            preseededWavetables: wt,
            allowClassicFallback: false);

        foreach (int ch in new[] { 3, 4 })
        {
            var rows = alloc.ChRows[ch];
            var downs = Enumerable.Range(0, 12).Where(r => rows[r].Cmd == Gt2Constants.CmdPortaDown && rows[r].Data > 0).ToList();
            var ups = Enumerable.Range(0, 12).Where(r => rows[r].Cmd == Gt2Constants.CmdPortaUp && rows[r].Data > 0).ToList();
            Assert.True(downs.Count >= 3, $"Expected continuous 0x02 across bend-down rows on ch {ch}, got {downs.Count}.");
            Assert.True(ups.Count >= 2, $"Expected continuous 0x01 across return-up rows on ch {ch}, got {ups.Count}.");
            Assert.True(downs.Last() < ups.First(), $"Expected bend down to finish before return up on ch {ch}.");
            // Literal STBL speeds must be non-zero and fit <= 255.
            int dPtr = rows[downs.First()].Data;
            Assert.InRange(dPtr, 1, alloc.Tables.StL.Count);
            Assert.True(alloc.Tables.StL[dPtr - 1] <= 0x7F);
            // In GT2 (gplay.c:408-418), CmdNone (or Data==0) stops the slide immediately after return-to-zero.
            var afterReturn = rows[ups.Last() + 1];
            Assert.True(afterReturn.Cmd == Gt2Constants.CmdNone || afterReturn.Data == 0,
                $"Expected slide stop (CmdNone or Data==0) after return-to-zero on ch {ch}, got {afterReturn.Cmd:X2}{afterReturn.Data:X2}.");
        }
    }

    [Fact]
    public void ChannelAllocator_EmitsTonePortaForMidiPortamentoCc_WithoutMedievalKeywords_AndNotAcrossRest()
    {
        var ocarina = new InstrumentDef
        {
            Id = 1,
            Name = "SF Ocarina",
            Ad = 0x19,
            Sr = 0x59, // BaseS = 5 (< 8!)
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedMelodic = true,
            BaseProg = 79,
            SidFontEntryId = "gm:079",
        };
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x11, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 4, Pitch = 72, Vel = 100, Dyn = 0.8, Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12 },
            // Touching legato note on ch 5 -> MUST emit CmdTonePorta (0x03)
            new() { Id = 2, R0 = 4, R1 = 8, Pitch = 76, Vel = 100, Dyn = 0.8, Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12 },
            // Gap of 2 rows (8..10) -> must NOT emit CmdTonePorta
            new() { Id = 3, R0 = 10, R1 = 14, Pitch = 79, Vel = 100, Dyn = 0.8, Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12 },
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 16, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [ocarina],
            preseededWavetables: wt,
            allowClassicFallback: false);

        Assert.Equal(Gt2Constants.CmdTonePorta, alloc.ChRows[5][4].Cmd);
        Assert.True(alloc.ChRows[5][4].Data > 0);
        Assert.NotEqual(Gt2Constants.CmdTonePorta, alloc.ChRows[5][10].Cmd);
    }

    [Fact]
    public void ChannelAllocator_MidiPortamento_DoesNotSwallowInstrumentChange_AndPrebentStartBendsFromNoteOn()
    {
        var instA = new InstrumentDef
        {
            Id = 1,
            Name = "SF Ocarina",
            Ad = 0x19,
            Sr = 0x59,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedMelodic = true,
            BaseProg = 79,
            SidFontEntryId = "gm:079",
        };
        var instB = new InstrumentDef
        {
            Id = 2,
            Name = "SF Lead 8",
            Ad = 0x09,
            Sr = 0x69,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            IsAutotunedMelodic = true,
            BaseProg = 87,
            SidFontEntryId = "gm:087",
        };
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x11, 0x00), (Gt2Constants.TableEndJump, 0x01)],
            [2] = [(0x21, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 4, Pitch = 72, Vel = 100, Dyn = 0.8, Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12 },
            // Instrument change on touching note (1 -> 2): MUST emit Inst = 2, NOT CmdTonePorta with Inst = 0!
            new() { Id = 2, R0 = 4, R1 = 8, Pitch = 76, Vel = 100, Dyn = 0.8, Prog = 87, Progs = [87], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 2, PortaTime = 12 },
            // Pre-bent note (curve[0].Semitones = -1.0) on ch 4 must bend downward cleanly from note-on frequency.
            new()
            {
                Id = 3, R0 = 0, R1 = 6, Pitch = 69, Vel = 100, Dyn = 0.8, Prog = 87, Progs = [87],
                Trk = 1, Prio = 10, PrefCh = 4, LockCh = 4, ForcedInst = 2, Pb = -1,
                PbCurve = [new(0.0, -1.0), new(6.0, -1.0)],
            },
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 12, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [instA, instB],
            preseededWavetables: wt,
            allowClassicFallback: false);

        Assert.Equal((byte)2, alloc.ChRows[5][4].Inst);
        Assert.NotEqual(Gt2Constants.CmdTonePorta, alloc.ChRows[5][4].Cmd);
        Assert.Contains(Enumerable.Range(0, 6), r => alloc.ChRows[4][r].Cmd == Gt2Constants.CmdPortaDown && alloc.ChRows[4][r].Data > 0);
    }

    [Fact]
    public void MidiPortamento_RetriggersBeforeDecayingEnvelopeSags_AndSkipsDecayShorteningOnChain()
    {
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x11, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        var oc = new InstrumentDef
        {
            Id = 1,
            Name = "SF Ocarina",
            Ad = 0x2F, // 16ms attack, 24s decay
            Sr = 0x85,
            WtPtr = 1,
            FirstWave = 0x07,
            BaseProg = 79,
            IsAutotunedMelodic = true,
            IsExplicitlyDryLayer = true,
        };

        // 16 touching notes (4 rows * 0.07s = 0.28s each -> 4.48s total) at low Dyn=0.23 (simulates CC7=30 -> S=2).
        var events = new List<QuantizedEvent>();
        for (int i = 0; i < 16; i++)
        {
            events.Add(new QuantizedEvent
            {
                Id = i + 1,
                R0 = i * 4,
                R1 = (i + 1) * 4,
                Pitch = 84 + (i % 4),
                Vel = 127,
                Dyn = 0.23,
                Prog = 79,
                Progs = [79],
                Trk = 0,
                Prio = 10,
                PrefCh = 5,
                LockCh = 5,
                ForcedInst = 1,
                PortaTime = 12,
            });
        }

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 70, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [oc],
            preseededWavetables: wt,
            allowClassicFallback: false);

        // No AD=2C decay-shortened clone should be created while notes participate in a portamento chain.
        Assert.DoesNotContain(alloc.Instruments, ins => ins.Id != 1 && (ins.Ad & 0x0F) < 0x0F);

        // Early touching note keeps 303 glide, while later notes must retrigger before ADSR drops > 3 dB.
        Assert.Equal(Gt2Constants.CmdTonePorta, alloc.ChRows[5][4].Cmd);
        int retriggersAfterStart = Enumerable.Range(1, 15)
            .Count(i => alloc.ChRows[5][i * 4].Cmd != Gt2Constants.CmdTonePorta);
        Assert.True(retriggersAfterStart >= 1, "Expected at least one ADSR retrigger during a 4.48s low-sustain portamento chain.");

        // Sustained S=15 patch must remain continuously glided across all touching notes.
        var sustLead = new InstrumentDef
        {
            Id = 1, Name = "Sust Lead", Ad = 0x0F, Sr = 0xF5, WtPtr = 1, FirstWave = 0x07, BaseProg = 79, IsAutotunedMelodic = true,
        };
        var sustEvents = events.Select(e => new QuantizedEvent
        {
            Id = e.Id, R0 = e.R0, R1 = e.R1, Pitch = e.Pitch, Vel = 127, Dyn = 1.0,
            Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12,
        }).ToList();
        var sustAlloc = ChannelAllocator.AllocateThreeChannels(
            sustEvents, totalRows: 70, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [sustLead],
            preseededWavetables: wt,
            allowClassicFallback: false);
        Assert.All(Enumerable.Range(1, 15), i => Assert.Equal(Gt2Constants.CmdTonePorta, sustAlloc.ChRows[5][i * 4].Cmd));
    }

    [Fact]
    public void MidiPortamento_OctaveLeap_RepeatsTonePortaAcrossRowsUntilTargetReached()
    {
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x11, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        var lead = new InstrumentDef
        {
            Id = 1, Name = "SF Ocarina", Ad = 0x2F, Sr = 0xF5, WtPtr = 1, FirstWave = 0x07, BaseProg = 79, IsAutotunedMelodic = true,
        };
        // G5 (79) -> G6 (91) (+12 semitones): at 4x multispeed and secPerRow=0.07s (~13 glide ticks/row),
        // STBL 0x80/0x01 needs ~17 ticks -> MUST repeat CmdTonePorta on row 8 as well as row 7!
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 7, Pitch = 79, Vel = 127, Dyn = 0.8, Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12 },
            new() { Id = 2, R0 = 7, R1 = 14, Pitch = 91, Vel = 127, Dyn = 0.8, Prog = 79, Progs = [79], Trk = 0, Prio = 10, PrefCh = 5, LockCh = 5, ForcedInst = 1, PortaTime = 12 },
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 16, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [lead],
            preseededWavetables: wt,
            allowClassicFallback: false);

        byte portaData = alloc.ChRows[5][7].Data;
        Assert.Equal(Gt2Constants.CmdTonePorta, alloc.ChRows[5][7].Cmd);
        Assert.True(portaData > 0);
        Assert.Equal(Gt2Constants.CmdTonePorta, alloc.ChRows[5][8].Cmd);
        Assert.Equal(portaData, alloc.ChRows[5][8].Data);
        Assert.Equal(Gt2Constants.CmdNone, alloc.ChRows[5][9].Cmd);
    }

    [Fact]
    public void MidiPortamento_TouchingNotesUsePreviousNoteOrigSr_NotBaseSustain()
    {
        var wt = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>
        {
            [1] = [(0x11, 0x00), (Gt2Constants.TableEndJump, 0x01)],
        };
        // High BaseS (0xF5) with medium decay (0x29): at Dyn=0.23 OrigSr ducks sustain sharply,
        // so touching portamento transitions MUST read prevEvC.OrigSr and retrigger rather than chaining forever.
        var lead = new InstrumentDef
        {
            Id = 1,
            Name = "Duckable Lead",
            Ad = 0x29,
            Sr = 0xF5,
            WtPtr = 1,
            FirstWave = 0x07,
            BaseProg = 79,
            IsAutotunedMelodic = true,
            IsExplicitlyDryLayer = true,
        };
        var events = new List<QuantizedEvent>();
        for (int i = 0; i < 16; i++)
        {
            events.Add(new QuantizedEvent
            {
                Id = i + 1,
                R0 = i * 4,
                R1 = (i + 1) * 4,
                Pitch = 79 + (i % 4),
                Vel = 127,
                Dyn = 0.23,
                Prog = 79,
                Progs = [79],
                Trk = 0,
                Prio = 10,
                PrefCh = 5,
                LockCh = 5,
                ForcedInst = 1,
                PortaTime = 12,
            });
        }

        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 70, secPerRow: 0.07, barRows: 8, multispeed: 4,
            numSids: 2,
            preseededInstruments: [lead],
            preseededWavetables: wt,
            allowClassicFallback: false);

        int retriggersAfterStart = Enumerable.Range(1, 15)
            .Count(i => alloc.ChRows[5][i * 4].Cmd != Gt2Constants.CmdTonePorta);
        Assert.True(retriggersAfterStart >= 1, "Expected ADSR retrigger when touching notes duck sustain via OrigSr.");
    }

    [Fact]
    public void SmfReader_RpnMsbResetsCents_AndCc5ZeroDoesNotForcePortamento()
    {
        var trk = new List<byte>();
        // Set RPN 0,0 -> 2 semitones + 50 cents
        AddVlq(trk, 0); trk.AddRange([0xB0, 101, 0]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 100, 0]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 6, 2]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 38, 50]);
        // Now update ONLY MSB (CC 6 = 4) -> cents MUST reset to 0 (range = ±4.0 st, NOT ±4.5 st!)
        AddVlq(trk, 0); trk.AddRange([0xB0, 6, 4]);
        // Enable CC65 with CC5 = 0 -> PortaTime must remain 0!
        AddVlq(trk, 0); trk.AddRange([0xB0, 65, 100]);
        AddVlq(trk, 0); trk.AddRange([0xB0, 5, 0]);
        AddVlq(trk, 0); trk.AddRange([0xC0, 87]);
        AddVlq(trk, 0); trk.AddRange([0x90, 69, 100]);
        AddVlq(trk, 240); trk.AddRange([0xE0, 0x00, 0x60]); // +4096 -> +2.0 st @ ±4.0 st
        AddVlq(trk, 240); trk.AddRange([0x80, 69, 0]);
        AddVlq(trk, 0); trk.AddRange([0xFF, 0x2F, 0x00]);

        string path = WriteTempSmf(trk.ToArray());
        try
        {
            var parsed = MidiParser.ParseMidiFull(path);
            var n = parsed.Tracks[0][0];
            Assert.Equal(0, n.PortamentoTime);
            Assert.NotNull(n.PitchBendCurve);
            Assert.Contains(n.PitchBendCurve!, p => p.DeltaTick == 240 && Math.Abs(p.Semitones - 2.0) < 0.05);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Quantizer_CoalescingMicroNote_ShiftsNextPitchBendCurveByStartDelta()
    {
        // Micro-note (20 ticks) at tick 0 with no bend, followed immediately at tick 20 by a long note (960 ticks)
        // carrying a pitch bend at DeltaTick = 240 (absolute tick 260).
        var tracks = new List<IReadOnlyList<MidiNoteRaw>>
        {
            new List<MidiNoteRaw>
            {
                new(0, 20, 69, 90, 87, 100, 127, 0, 0),
                new(20, 960, 69, 100, 87, 100, 127, 0, -1, null, [new(0, 0.0), new(240, -1.0)]),
            },
        };
        var (events, _, _) = MidiParser.NormalizeAndQuantizeTracks(tracks, grid: 60.0, division: 480);
        var ev = Assert.Single(events, e => e.Pitch == 69);
        Assert.NotNull(ev.PbCurve);
        // Absolute bend tick 260 relative to merged note start 0 at grid=60 -> DeltaRow ≈ 260/60 = 4.333 (NOT 240/60 = 4.000!)
        Assert.Contains(ev.PbCurve!, p => Math.Abs(p.Semitones - (-1.0)) < 0.05 && Math.Abs(p.DeltaRow - (260.0 / 60.0)) < 0.05);
    }
}
