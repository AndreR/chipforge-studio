using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;
using Xunit;

namespace ChipForge.Tests;

public sealed class AudioJudgeStage1Tests
{
    private static ParsedSngSong BuildSyntheticSong(
        int numSids,
        bool withFilter,
        bool multiVoiceFiltered,
        bool withComboDrum,
        bool withInlineArp,
        bool withLoop)
    {
        int nCh = numSids * 3;
        int patRows = 16;
        int totalRows = 32;

        var tables = new SongTables();
        // WT 1: Saw + Gate (0x21), stop (0xFF 0x00)
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        // WT 3: Combo drum prefix (2 ticks noise 0x81 + hold 0x01) -> Saw tonal lock (0x21) -> stop
        tables.WtL.Add(0x81); tables.WtR.Add(0x80);
        tables.WtL.Add(0x01); tables.WtR.Add(0x80);
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
        // WT 7: Pulse + Gate (0x41), stop
        tables.WtL.Add(0x41); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);

        // FT 1: LP mode (0x90), Res=10, Mask=V0+V1 (0xA3) or V0 only (0xA1), cutoff 0x18, sweep down
        if (withFilter)
        {
            byte mask = multiVoiceFiltered ? (byte)0x03 : (byte)0x01;
            tables.FtL.Add(0x90); tables.FtR.Add((byte)(0xB0 | mask));
            tables.FtL.Add(0x00); tables.FtR.Add(0x22);
            tables.FtL.Add(0x08); tables.FtR.Add(0x02);
            tables.FtL.Add(0xFF); tables.FtR.Add(0x00);
        }

        // PT 1: Set pulse 0x0600, stop
        tables.PtL.Add(0x86); tables.PtR.Add(0x00);
        tables.PtL.Add(0xFF); tables.PtR.Add(0x00);

        var insts = new List<InstrumentDef>
        {
            new()
            {
                Id = 1,
                Name = "Lead Saw",
                Ad = 0x08,
                Sr = 0xF6,
                GateTimer = 0x02,
                FirstWave = 0x09,
                WtPtr = 1,
                FtPtr = withFilter ? 1 : 0,
            },
            new()
            {
                Id = 2,
                Name = withComboDrum ? "combo:SnareBass" : "Pulse Voice",
                Ad = 0x08,
                Sr = 0xF5,
                GateTimer = 0x02,
                FirstWave = 0x09,
                WtPtr = withComboDrum ? 3 : 7,
                PtPtr = withComboDrum ? 0 : 1,
            },
        };

        var patterns = new List<List<TrackerRow>>();
        for (int p = 0; p < 2; p++)
        {
            var pat = new List<TrackerRow>(patRows);
            for (int r = 0; r < patRows; r++)
                pat.Add(TrackerRow.Empty);
            patterns.Add(pat);
        }

        // Pattern 0: note on row 0 (and optional inline arp on row 4)
        patterns[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 };
        if (withInlineArp)
            patterns[0][4] = new TrackerRow { Note = Gt2Constants.NoteRest, Inst = 0, Cmd = Gt2Constants.CmdArpeggio, Data = 0x37 };
        patterns[0][8] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 55), Inst = 1 };

        // Pattern 1: combo drum or second note
        patterns[1][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 43), Inst = 2 };
        patterns[1][8] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 45), Inst = 2 };

        var expanded = new TrackerRow[nCh][];
        var orders = new List<byte[]>(nCh);
        var loopIndices = new int[nCh];
        for (int ch = 0; ch < nCh; ch++)
        {
            var col = new TrackerRow[totalRows];
            for (int r = 0; r < totalRows; r++)
                col[r] = TrackerRow.Empty;

            if (ch == 0)
            {
                for (int r = 0; r < patRows; r++) col[r] = patterns[0][r];
                for (int r = 0; r < patRows; r++) col[patRows + r] = patterns[0][r];
                orders.Add([0x00, 0x00, 0xFF, withLoop ? (byte)0x00 : (byte)0x01]);
            }
            else if (ch == 1 && (multiVoiceFiltered || withComboDrum))
            {
                for (int r = 0; r < patRows; r++) col[r] = patterns[1][r];
                for (int r = 0; r < patRows; r++) col[patRows + r] = patterns[1][r];
                orders.Add([0x01, 0x01, 0xFF, withLoop ? (byte)0x00 : (byte)0x01]);
            }
            else if (numSids >= 2 && ch == 3)
            {
                col[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 36), Inst = 1 };
                col[16] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 38), Inst = 1 };
                orders.Add([0x00, 0x00, 0xFF, withLoop ? (byte)0x00 : (byte)0x01]);
            }
            else
            {
                orders.Add([0x00, 0x00, 0xFF, withLoop ? (byte)0x00 : (byte)0x01]);
            }
            loopIndices[ch] = withLoop ? 0 : -1;
            expanded[ch] = col;
        }

        return new ParsedSngSong
        {
            Title = "AudioJudgeStage1",
            Author = "Test",
            Copyright = "2026",
            NumSids = numSids,
            DetectedMultispeed = 1,
            IsNtsc = false,
            InitialTempoTicks = 6,
            Instruments = insts,
            Tables = tables,
            Patterns = patterns,
            ChannelOrders = orders,
            ChannelLoopOrderIndices = loopIndices,
            ExpandedRows = expanded,
            TotalRows = totalRows,
            SecPerRow = 6.0 / 50.0,
            EstimatedBpm = 125.0,
            BarRows = 16,
        };
    }

    [Fact]
    public void FfiStructs_MatchRustLayoutSizesAndOffsets()
    {
        Assert.Equal(20, Marshal.SizeOf<NativeTickAttribution>());
        Assert.Equal(0, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.RowIndex)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.Bar)).ToInt32());
        Assert.Equal(6, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.BeatX100)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.PatternIndex)).ToInt32());
        Assert.Equal(10, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.MidiChannel)).ToInt32());
        Assert.Equal(11, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.MidiNote)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.PresetId)).ToInt32());
        Assert.Equal(14, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.TierCellId)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.Flags)).ToInt32());
        Assert.Equal(18, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.ComboDrumTicks)).ToInt32());
        Assert.Equal(19, Marshal.OffsetOf<NativeTickAttribution>(nameof(NativeTickAttribution.AccompanimentStyleId)).ToInt32());

        Assert.Equal(28, Marshal.SizeOf<NativeDiagCaptureConfig>());
        Assert.Equal(216, Marshal.SizeOf<NativeDiagCaptureReport>());
        Assert.Equal(64, Marshal.OffsetOf<NativeDiagCaptureReport>(nameof(NativeDiagCaptureReport.ChipPanL)).ToInt32());
        Assert.Equal(196, Marshal.OffsetOf<NativeDiagCaptureReport>(nameof(NativeDiagCaptureReport.LoopSeamMaxStep)).ToInt32());
        Assert.Equal(208, Marshal.OffsetOf<NativeDiagCaptureReport>(nameof(NativeDiagCaptureReport.TickSnapshotCount)).ToInt32());
    }

    [Fact]
    public void CaptureSng_Mos8580_PreservesSuperpositionAndExtractsAttribution()
    {
        var sng = BuildSyntheticSong(
            numSids: 1,
            withFilter: true,
            multiVoiceFiltered: true,
            withComboDrum: true,
            withInlineArp: true,
            withLoop: false);

        var rep = AudioJudgeCaptureService.CaptureSng(sng, new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            ChipModels = [SidChipModel.Mos8580],
            NormalizeLufs = true,
            TargetLufs = -16.0f,
            PrerollMs = 250,
        });

        Assert.Equal(48_000u, rep.SampleRate);
        Assert.Equal(1, rep.NumSids);
        Assert.True(rep.TotalFrames > 100_000);
        Assert.True(rep.LastActiveFrame > rep.FirstActiveFrame);
        Assert.True(rep.TickSnapshotCount > 0);
        Assert.True(rep.ChipMaxImdResidual[0] < 1e-4f,
            $"Expected linear MOS 8580 IMD residual < 1e-4, got {rep.ChipMaxImdResidual[0]}");
        Assert.True(rep.VoicePostRms[0] > 0.01f);
        Assert.True(rep.VoicePostRms[1] > 0.01f);
        Assert.True(Math.Abs(rep.SidDcOffset) < 0.02f);

        // Verify TickAttributionMap coordinates, inline arp, and combo drum prefix ticks
        var attr = rep.Attribution;
        var cellV0R0 = attr.GetCell(0, 0);
        Assert.Equal(1, cellV0R0.Bar);
        Assert.Equal(100, cellV0R0.BeatX100);
        Assert.Equal(0, cellV0R0.PatternIndex);
        Assert.Equal(1, cellV0R0.PresetId);
        Assert.Equal(48 + Gt2Constants.MidiNoteOffset, cellV0R0.MidiNote);

        var cellV0R4 = attr.GetCell(0, 4);
        Assert.Equal(200, cellV0R4.BeatX100);
        Assert.True((cellV0R4.Flags & DiagAttrFlags.InlineArp) != 0);

        var cellV1R16 = attr.GetCell(1, 16);
        Assert.Equal(2, cellV1R16.Bar);
        Assert.Equal(1, cellV1R16.PatternIndex);
        Assert.True((cellV1R16.Flags & DiagAttrFlags.ComboDrum) != 0);
        Assert.True(cellV1R16.ComboDrumTicks >= 2,
            $"Expected combo drum prefix ticks >= 2, got {cellV1R16.ComboDrumTicks}");
    }

    [Fact]
    public void CaptureSng_Mos6581_DistinguishesMultiVoiceFilterImdFromSingleVoice()
    {
        var singleVoice = BuildSyntheticSong(
            numSids: 1,
            withFilter: true,
            multiVoiceFiltered: false,
            withComboDrum: false,
            withInlineArp: false,
            withLoop: false);
        var multiVoice = BuildSyntheticSong(
            numSids: 1,
            withFilter: true,
            multiVoiceFiltered: true,
            withComboDrum: false,
            withInlineArp: false,
            withLoop: false);

        var opts6581 = new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            ChipModels = [SidChipModel.Mos6581],
            NormalizeLufs = false,
            PrerollMs = 250,
        };

        var repSingle = AudioJudgeCaptureService.CaptureSng(singleVoice, opts6581);
        var repMulti = AudioJudgeCaptureService.CaptureSng(multiVoice, opts6581);

        Assert.True(repSingle.ChipMaxImdResidual[0] < 1e-4f,
            $"Expected single-voice 6581 IMD residual near 0, got {repSingle.ChipMaxImdResidual[0]}");
        Assert.True(repMulti.ChipMaxImdResidual[0] > 1e-4f,
            $"Expected multi-voice filtered 6581 IMD residual > 1e-4, got {repMulti.ChipMaxImdResidual[0]}");
    }

    [Fact]
    public void CaptureSng_MultiSidStereoAndLoopWrap_ExposeExactPanWeightsAndSeam()
    {
        var sng = BuildSyntheticSong(
            numSids: 2,
            withFilter: false,
            multiVoiceFiltered: false,
            withComboDrum: false,
            withInlineArp: false,
            withLoop: true);

        var repNoWrap = AudioJudgeCaptureService.CaptureSng(sng, new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            StereoMode = 1, // VICE Stereo
            LoopRowOverride = -1,
            LoopWrapMs = 0,
            PrerollMs = 250,
        });
        Assert.Equal(-1L, repNoWrap.LoopSeamFrame);
        Assert.Equal(1.0f, repNoWrap.ChipPanL[0], 3);
        Assert.Equal(0.0f, repNoWrap.ChipPanR[0], 3);
        Assert.Equal(0.0f, repNoWrap.ChipPanL[1], 3);
        Assert.Equal(1.0f, repNoWrap.ChipPanR[1], 3);

        var repWrap = AudioJudgeCaptureService.CaptureSng(sng, new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            StereoMode = 2, // Headphone Crossfeed
            LoopRowOverride = 0,
            LoopWrapMs = 400,
            PrerollMs = 250,
        });
        Assert.Equal(0, repWrap.Attribution.LoopRow);
        Assert.Equal((long)repNoWrap.TotalFrames, repWrap.LoopSeamFrame);
        Assert.Equal(repNoWrap.TotalFrames + 19_200UL, repWrap.TotalFrames);
        Assert.Equal(0.85f, repWrap.ChipPanL[0], 3);
        Assert.Equal(0.25f, repWrap.ChipPanR[0], 3);
        Assert.Equal(0.25f, repWrap.ChipPanL[1], 3);
        Assert.Equal(0.85f, repWrap.ChipPanR[1], 3);
        Assert.True(float.IsFinite(repWrap.LoopSeamMaxStep));
    }

    [Fact]
    public void CaptureSng_UnfilteredVoice_PreAndPostRmsMatchWithinHalfDb()
    {
        var sng = BuildSyntheticSong(
            numSids: 1,
            withFilter: false,
            multiVoiceFiltered: false,
            withComboDrum: false,
            withInlineArp: false,
            withLoop: false);

        var rep = AudioJudgeCaptureService.CaptureSng(sng, new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            ChipModels = [SidChipModel.Mos8580],
            NormalizeLufs = false,
            PrerollMs = 250,
        });

        float preRms = rep.VoicePreRms[0];
        float postRms = rep.VoicePostRms[0];
        Assert.True(preRms > 1e-3f && postRms > 1e-3f);
        double diffDb = 20.0 * Math.Log10(postRms / preRms);
        Assert.True(Math.Abs(diffDb) < 0.5,
            $"Expected unfiltered VoicePreRms vs VoicePostRms within 0.5 dB, got {diffDb:F3} dB (pre={preRms}, post={postRms})");
    }

    [Fact]
    public void FromConversion_AssignsDistinctMidiChannelsForTwoTrackMidi()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_aj_s1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string midPath = Path.Combine(tmpDir, "two_track.mid");
            string sngPath = Path.Combine(tmpDir, "two_track.sng");
            File.WriteAllBytes(midPath, BuildTwoTrackMelodicMidi());

            var opts = new ConversionOptions
            {
                MidiPath = midPath,
                SngPath = sngPath,
                NumSids = 1,
                Multispeed = 1,
                SidModel = SidChipModel.Mos8580,
                Accompany = AccompanimentMode.Off,
            };

            var pipeline = new ConversionPipeline();
            var res = pipeline.Convert(opts, _ => { }, TestContext.Current.CancellationToken);
            var attr = TickAttributionMap.FromConversion(opts, res);

            var matchedChannels = new HashSet<int>();
            for (int v = 0; v < attr.NumVoices; v++)
            {
                for (int r = 0; r < attr.TotalRows; r++)
                {
                    var cell = attr.GetCell(v, r);
                    if (cell.MidiChannel >= 0)
                        matchedChannels.Add(cell.MidiChannel);
                }
            }

            Assert.Contains(0, matchedChannels);
            Assert.Contains(1, matchedChannels);
            Assert.True(matchedChannels.Count >= 2,
                $"Expected at least 2 distinct MIDI channels (0 and 1), got [{string.Join(", ", matchedChannels)}]");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildTwoTrackMelodicMidi()
    {
        static void WriteVlq(List<byte> dst, int value)
        {
            uint v = (uint)Math.Max(0, value);
            var buf = new byte[4];
            int count = 0;
            buf[count++] = (byte)(v & 0x7F);
            while ((v >>= 7) > 0)
                buf[count++] = (byte)((v & 0x7F) | 0x80);
            for (int i = count - 1; i >= 0; i--)
                dst.Add(buf[i]);
        }

        static byte[] MakeChunk(string id, byte[] payload)
        {
            var outBytes = new byte[8 + payload.Length];
            for (int i = 0; i < 4; i++) outBytes[i] = (byte)id[i];
            BinaryPrimitives.WriteInt32BigEndian(outBytes.AsSpan(4, 4), payload.Length);
            payload.CopyTo(outBytes, 8);
            return outBytes;
        }

        static byte[] BuildTrack(byte channel, byte program, int[] notes, int durTicks)
        {
            var t = new List<byte>();
            t.AddRange([0x00, (byte)(0xC0 | channel), program]);
            foreach (int p in notes)
            {
                t.AddRange([0x00, (byte)(0x90 | channel), (byte)p, 100]);
                WriteVlq(t, durTicks);
                t.AddRange([(byte)(0x80 | channel), (byte)p, 0]);
            }
            t.AddRange([0x00, 0xFF, 0x2F, 0x00]);
            return MakeChunk("MTrk", t.ToArray());
        }

        var header = new byte[6];
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(0, 2), 1); // format 1
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(2, 2), 3); // tempo + 2 melodic tracks
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(4, 2), 480);

        // Tempo track: 120 BPM (500_000 us/quarter)
        var tempoTrack = MakeChunk("MTrk", [
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xFF, 0x2F, 0x00,
        ]);
        var leadTrack = BuildTrack(0, 73, [72, 74, 76, 79], 480); // Flute
        var bassTrack = BuildTrack(1, 33, [36, 36, 43, 43], 480); // Finger Bass

        var full = new List<byte>();
        full.AddRange(MakeChunk("MThd", header));
        full.AddRange(tempoTrack);
        full.AddRange(leadTrack);
        full.AddRange(bassTrack);
        return full.ToArray();
    }

    [Fact]
    public void ExtractDryMidiEvents_TrimsLeadingSilenceToZero_WhilePinningLeadInControls()
    {
        static byte[] MakeChunk(string id, byte[] data)
        {
            var buf = new byte[8 + data.Length];
            System.Text.Encoding.ASCII.GetBytes(id, buf.AsSpan(0, 4));
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), data.Length);
            data.CopyTo(buf, 8);
            return buf;
        }

        // Format 0, 480 ppq, 120 BPM (500_000 us/quarter): ProgramChange at tick 0, CC7 at tick 240, first note at tick 960 (1.0s).
        var header = new byte[6];
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteInt16BigEndian(header.AsSpan(4, 2), 480);

        byte[] trackData =
        [
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20, // tick 0: 120 BPM
            0x00, 0xC0, 73,                            // tick 0: Flute
            0x81, 0x70, 0xB0, 0x07, 100,               // tick 240: CC7=100
            0x85, 0x50, 0x90, 72, 100,                 // tick 960: NoteOn C5 (1.0s lead-in silence!)
            0x83, 0x60, 0x80, 72, 0,                   // tick 1440: NoteOff C5 (0.5s dur)
            0x00, 0xFF, 0x2F, 0x00,
        ];

        string tmpMid = Path.Combine(Path.GetTempPath(), $"cf_leadin_{Guid.NewGuid():N}.mid");
        try
        {
            var full = new List<byte>();
            full.AddRange(MakeChunk("MThd", header));
            full.AddRange(MakeChunk("MTrk", trackData));
            File.WriteAllBytes(tmpMid, [.. full]);

            var (notes, ctrls) = AudioJudgeCaptureService.ExtractDryMidiEvents(tmpMid);
            Assert.Single(notes);
            Assert.InRange(notes[0].StartSec, 0f, 1e-4f);
            Assert.InRange(notes[0].DurSec, 0.49f, 0.51f);
            Assert.NotEmpty(ctrls);
            Assert.All(ctrls, c => Assert.InRange(c.TimeSec, 0f, 1e-4f));
        }
        finally
        {
            if (File.Exists(tmpMid))
                File.Delete(tmpMid);
        }
    }
}
