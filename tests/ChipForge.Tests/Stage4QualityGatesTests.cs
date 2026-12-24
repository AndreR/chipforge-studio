using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

[Collection("PreviewAudioService")]
public sealed class Stage4QualityGatesTests
{
    [Fact]
    public void HardwareGate_EndToEndConversion_ZeroMod256WrapsZeroFFHangsZeroNoWfZeroHolzfloeteOnPerc()
    {
        string tmpDir = CreateTempDir("s4_e2e");
        try
        {
            string midPath = Path.Combine(tmpDir, "multi_track_8bars.mid");
            string sfPath = Path.Combine(tmpDir, "gate_pack.sidfont");
            File.WriteAllBytes(midPath, BuildRealisticMultiTrackMidi());
            SidFontArchive.Save(sfPath, BuildCleanSyntheticSidFont(multispeed: 4));

            var pipeline = new ConversionPipeline();
            foreach (int numSids in new[] { 1, 2, 3 })
            {
                string sngOut = Path.Combine(tmpDir, $"out_{numSids}sid.sng");
                var res = pipeline.Convert(
                    new ConversionOptions
                    {
                        MidiPath = midPath,
                        SngPath = sngOut,
                        SidFontPath = sfPath,
                        NumSids = numSids,
                        Multispeed = 4,
                        SidModel = SidChipModel.Mos8580,
                        Autotune = true,
                        Accompany = AccompanimentMode.Off,
                    },
                    _ => { },
                    TestContext.Current.CancellationToken);

                Assert.True(File.Exists(res.SngPath));
                ParsedSngSong parsed = SngReader.ReadFile(res.SngPath);
                Assert.Equal(numSids, parsed.NumSids);

                Assert.InRange(parsed.Instruments.Count, 1, Gt2Constants.MaxInstruments);
                Assert.True(parsed.Tables.WtL.Count <= Gt2Constants.MaxTableRows, $"WTBL exceeded 255 rows: {parsed.Tables.WtL.Count}");
                Assert.True(parsed.Tables.PtL.Count <= Gt2Constants.MaxTableRows, $"PTBL exceeded 255 rows: {parsed.Tables.PtL.Count}");
                Assert.True(parsed.Tables.FtL.Count <= Gt2Constants.MaxTableRows, $"FTBL exceeded 255 rows: {parsed.Tables.FtL.Count}");
                Assert.True(parsed.Tables.StL.Count <= Gt2Constants.MaxTableRows, $"STBL exceeded 255 rows: {parsed.Tables.StL.Count}");

                // Strict 6502 invariant check: 0 Mod-256 wraps, 0 out-of-range jumps, 0 FF->FF hangs, 0 NO_WF wavetables.
                List<string> warnings = TablePruner.Validate6502Tables(
                    parsed.Tables, parsed.Instruments, throwOnNoWaveform: true);
                Assert.Empty(warnings);

                // Zero Holzfloete fallback / melodic-on-drum misassignment.
                Assert.DoesNotContain(
                    parsed.Instruments,
                    ins => ins.Name.Contains("Holzfloete", StringComparison.OrdinalIgnoreCase));

                var drumInstIds = parsed.Instruments
                    .Where(ins => ins.Name.StartsWith("SF Dr", StringComparison.Ordinal))
                    .Select(ins => ins.Id)
                    .ToHashSet();
                Assert.NotEmpty(drumInstIds);

                int triggeredDrumHits = 0;
                for (int ch = 0; ch < parsed.ExpandedRows.Length; ch++)
                {
                    for (int r = 0; r < parsed.TotalRows; r++)
                    {
                        TrackerRow cell = parsed.ExpandedRows[ch][r];
                        if (cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && drumInstIds.Contains(cell.Inst))
                            triggeredDrumHits++;
                    }
                }
                Assert.True(triggeredDrumHits >= 4, $"Expected active SidFont percussion hits in {numSids}-SID output, got {triggeredDrumHits}.");
            }
        }
        finally
        {
            TryDeleteDir(tmpDir);
        }
    }

    [Fact]
    public void HardwareGate_PlaybackSnapshotCompaction_ZeroMod256WrapsAndPreservesTableIntegrity()
    {
        var tables = new SongTables();
        // Seed > 260 unreachable WT and FT rows so active pointers start past byte.MaxValue (255).
        for (int i = 0; i < 264; i++)
        {
            tables.WtL.Add(0x21);
            tables.WtR.Add((byte)(i & 0x0F));
            tables.FtL.Add(0x00);
            tables.FtR.Add((byte)((i * 3) & 0xFF));
        }

        int rawWtPtr = tables.WtL.Count + 1;
        tables.WtL.Add(0x81); tables.WtR.Add(0x00);
        tables.WtL.Add(0x41); tables.WtR.Add(0x00);
        tables.AppendWtJump(rawWtPtr + 1); // symbolic jump > 255 back to sustain 0x41

        int rawFtPtr = tables.FtL.Count + 1;
        tables.FtL.Add(Gt2Constants.FilterLp); tables.FtR.Add(0x47);
        tables.FtL.Add(0x01); tables.FtR.Add(0x02);
        tables.AppendFtJump(rawFtPtr + 1); // symbolic jump > 255 back to sweep row

        Assert.True(rawWtPtr > Gt2Constants.MaxTableRows);
        Assert.True(rawFtPtr > Gt2Constants.MaxTableRows);
        Assert.True(tables.HasJumpTargetAbove255());

        var instruments = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "UnusedDummy", WtPtr = 1, FtPtr = 1, FirstWave = 0xFF },
            new() { Id = 4, Name = "ActiveHighPtr", Ad = 0x08, Sr = 0xA6, WtPtr = rawWtPtr, FtPtr = rawFtPtr, FirstWave = 0xFF, GateTimer = 0x07 },
        };

        var chRows = new TrackerRow[3][];
        for (int c = 0; c < 3; c++)
        {
            chRows[c] = new TrackerRow[16];
            for (int r = 0; r < 16; r++)
                chRows[c][r] = TrackerRow.Empty;
        }
        chRows[0][0] = new TrackerRow { Note = 0x6C, Inst = 4 };
        chRows[0][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var (snapInsts, snapRows, snapTables) = TablePruner.CompactForPlaybackSnapshot(
            instruments, chRows, totalRows: 16, tables, multispeed: 4);

        Assert.True(snapTables.WtL.Count <= Gt2Constants.MaxTableRows);
        Assert.True(snapTables.PtL.Count <= Gt2Constants.MaxTableRows);
        Assert.True(snapTables.FtL.Count <= Gt2Constants.MaxTableRows);
        Assert.True(snapTables.StL.Count <= Gt2Constants.MaxTableRows);
        Assert.False(snapTables.HasJumpTargetAbove255());

        List<string> warnings = TablePruner.Validate6502Tables(snapTables, snapInsts, throwOnNoWaveform: true);
        Assert.Empty(warnings);

        Assert.Single(snapInsts);
        int compactedWtPtr = snapInsts[0].WtPtr;
        int compactedFtPtr = snapInsts[0].FtPtr;
        Assert.InRange(compactedWtPtr, 1, snapTables.WtL.Count);
        Assert.InRange(compactedFtPtr, 1, snapTables.FtL.Count);
        Assert.Equal((byte)1, snapRows[0][0].Inst);

        // Verify exact jump targets survived compaction without Mod-256 wraparound.
        Assert.Equal(Gt2Constants.TableEndJump, snapTables.WtL[compactedWtPtr + 1]);
        Assert.Equal((byte)(compactedWtPtr + 1), snapTables.WtR[compactedWtPtr + 1]);
        Assert.Equal(Gt2Constants.TableEndJump, snapTables.FtL[compactedFtPtr + 1]);
        Assert.Equal((byte)(compactedFtPtr + 1), snapTables.FtR[compactedFtPtr + 1]);
    }

    [Fact]
    public void HardwareGate_RenderedSidAudio_ZeroClippingAndContinuousActivityWithout6502Hang()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping rendered SID audio gate.");

        string tmpDir = CreateTempDir("s4_audio");
        try
        {
            string midPath = Path.Combine(tmpDir, "render_8bars.mid");
            string sfPath = Path.Combine(tmpDir, "render_pack.sidfont");
            File.WriteAllBytes(midPath, BuildRealisticMultiTrackMidi());
            SidFontArchive.Save(sfPath, BuildCleanSyntheticSidFont(multispeed: 4));

            var pipeline = new ConversionPipeline();
            foreach (int numSids in new[] { 1, 2 })
            {
                string sngOut = Path.Combine(tmpDir, $"render_{numSids}sid.sng");
                ConversionResult res = pipeline.Convert(
                    new ConversionOptions
                    {
                        MidiPath = midPath,
                        SngPath = sngOut,
                        SidFontPath = sfPath,
                        NumSids = numSids,
                        Multispeed = 4,
                        SidModel = SidChipModel.Mos8580,
                        Autotune = true,
                        Accompany = AccompanimentMode.Off,
                    },
                    _ => { },
                    TestContext.Current.CancellationToken);

                ParsedSngSong sng = SngReader.ReadFile(res.SngPath);
                double[] rowTimes = SidAudioVerifier.BuildRowTimesFromSng(sng);
                float[] pcm = RenderSngToMonoPcm(sng, rowTimes, sidModel: "8580", out uint sampleRate);

                Assert.True(pcm.Length > sampleRate, $"Rendered audio buffer too short for {numSids}-SID: {pcm.Length} samples.");

                int clippedSamples = 0;
                double sum = 0.0;
                double sumSq = 0.0;
                for (int i = 0; i < pcm.Length; i++)
                {
                    float x = pcm[i];
                    Assert.True(float.IsFinite(x), $"Non-finite sample at index {i} in {numSids}-SID render.");
                    if (MathF.Abs(x) >= 0.999f)
                        clippedSamples++;
                    sum += x;
                    sumSq += x * (double)x;
                }

                Assert.Equal(0, clippedSamples);

                double fullRms = Math.Sqrt(sumSq / pcm.Length);
                double fullMean = sum / pcm.Length;
                Assert.True(fullRms > 1e-4, $"Rendered {numSids}-SID audio is silent (rms={fullRms:E3}).");
                double dcRatio = Math.Abs(fullMean) / fullRms;
                Assert.True(dcRatio <= 0.15, $"DC offset ratio too high for {numSids}-SID: {dcRatio:F4} > 0.15.");

                // Active span from first note row to last active note row end: verify continuous activity in all 3 thirds.
                (int firstRow, int lastActiveRow) = FindActiveNoteRowSpan(sng);
                Assert.True(lastActiveRow > firstRow);
                int startSample = Math.Clamp((int)(rowTimes[firstRow] * sampleRate), 0, pcm.Length - 1);
                int endSample = Math.Clamp((int)(rowTimes[Math.Min(sng.TotalRows, lastActiveRow + 1)] * sampleRate), startSample + 3, pcm.Length);
                int activeLen = endSample - startSample;
                int thirdLen = activeLen / 3;
                Assert.True(thirdLen > 256);

                for (int t = 0; t < 3; t++)
                {
                    int s0 = startSample + t * thirdLen;
                    int count = t == 2 ? (endSample - s0) : thirdLen;
                    double thirdRms = SongMixPostOptimizer.ComputeRms(pcm.AsSpan(s0, count));
                    Assert.True(thirdRms > 1e-4, $"Possible 6502 hang / dropout in active third {t + 1}/3 ({numSids}-SID): rms={thirdRms:E3}.");
                }

                SidAudioAuditReport audit = SidAudioVerifier.VerifyPcm(pcm, sampleRate, sng, rowTimes);
                Assert.True(audit.Passed, $"SidAudioVerifier failed for {numSids}-SID: {string.Join("; ", audit.Issues)}");
            }
        }
        finally
        {
            TryDeleteDir(tmpDir);
        }
    }

    [Fact]
    public void PerceptualGate_ReferenceRelativeMixScore_SeparatesCleanFromDcClippedAndDetunedAudio()
    {
        const int sampleRate = 22050;
        int len = (int)(sampleRate * 1.5);

        var refMono = new float[len];
        var refLeadMono = new float[len];
        var cleanSidMono = new float[len];
        var cleanSidLeadMono = new float[len];
        var dcClippedSidMono = new float[len];
        var detunedSidMono = new float[len];
        var detunedSidLeadMono = new float[len];
        var muffledSidMono = new float[len];
        var muffledSidLeadMono = new float[len];

        static float SynthHarmonicVoice(double t, double f0, ReadOnlySpan<float> harmonicWeights)
        {
            float sum = 0.0f;
            for (int h = 0; h < harmonicWeights.Length; h++)
                sum += harmonicWeights[h] * MathF.Sin((float)(2.0 * Math.PI * f0 * (h + 1) * t));
            return sum;
        }

        ReadOnlySpan<float> leadHarm = [0.24f, 0.14f, 0.08f, 0.04f, 0.02f];
        ReadOnlySpan<float> bassHarm = [0.22f, 0.10f, 0.05f];
        ReadOnlySpan<float> accHarm = [0.14f, 0.07f, 0.04f, 0.02f];

        for (int i = 0; i < len; i++)
        {
            double t = i / (double)sampleRate;
            float leadEnv = 0.35f + 0.65f * MathF.Pow(0.5f + 0.5f * MathF.Sin((float)(2.0 * Math.PI * 3.5 * t)), 1.5f);
            float bassEnv = 0.45f + 0.55f * (0.5f + 0.5f * MathF.Cos((float)(2.0 * Math.PI * 2.0 * t)));
            float accEnv = 0.50f + 0.50f * (0.5f + 0.5f * MathF.Sin((float)(2.0 * Math.PI * 1.25 * t)));

            // Reference: polyphonic A-minor/C-major harmonic texture (lead A4=440, bass A2=110, chord C4=261.63 + E4=329.63).
            float lead = leadEnv * SynthHarmonicVoice(t, 440.0, leadHarm);
            float bass = bassEnv * SynthHarmonicVoice(t, 110.0, bassHarm);
            float acc = accEnv * (SynthHarmonicVoice(t, 261.63, accHarm) + SynthHarmonicVoice(t, 329.63, accHarm));
            float mix = lead + bass + acc;

            refLeadMono[i] = lead;
            refMono[i] = mix;

            // Clean SID candidate: mild non-linear harmonic saturation preserving pitch, envelope modulation, and balance.
            cleanSidLeadMono[i] = MathF.Tanh(1.25f * lead) / 1.25f;
            cleanSidMono[i] = MathF.Tanh(1.25f * mix) / 1.25f;

            // Degraded (a): DC-thump + hard clipping.
            dcClippedSidMono[i] = Math.Clamp(2.5f * mix + 0.42f, -1.0f, 1.0f);

            // Degraded (b): detuned chroma (tritone / +6 semitones shift on all voices).
            float tritoneScale = MathF.Pow(2.0f, 6.0f / 12.0f);
            float detLead = leadEnv * SynthHarmonicVoice(t, 440.0 * tritoneScale, leadHarm);
            float detBass = bassEnv * SynthHarmonicVoice(t, 110.0 * tritoneScale, bassHarm);
            float detAcc = accEnv * (SynthHarmonicVoice(t, 261.63 * tritoneScale, accHarm) + SynthHarmonicVoice(t, 329.63 * tritoneScale, accHarm));
            detunedSidLeadMono[i] = detLead;
            detunedSidMono[i] = detLead + detBass + detAcc;

            // Degraded (c): muffled LP-only spectral collapse (sub-fundamental only, upper harmonics and envelope dynamics collapsed).
            float muffled = 0.35f * MathF.Sin((float)(2.0 * Math.PI * 110.0 * t))
                + 0.04f * MathF.Sin((float)(2.0 * Math.PI * 220.0 * t));
            muffledSidMono[i] = muffled;
            muffledSidLeadMono[i] = 0.05f * muffled;
        }

        MixScoreBreakdown cleanScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            refMono, cleanSidMono, refLeadMono, cleanSidLeadMono, sampleRate);

        Assert.True(cleanScore.RefRelativeDcAndPeakPenalty <= 0.05, $"Clean DC/peak penalty too high: {cleanScore.RefRelativeDcAndPeakPenalty:F4}");
        Assert.True(cleanScore.ChromaLoss <= 0.15, $"Clean chroma loss too high: {cleanScore.ChromaLoss:F4}");
        Assert.True(cleanScore.MultiBandSpectralBalanceLoss <= 0.25, $"Clean multiband loss too high: {cleanScore.MultiBandSpectralBalanceLoss:F4}");
        Assert.True(cleanScore.Erb2DContrastLoss <= 0.25, $"Clean ERB 2D loss too high: {cleanScore.Erb2DContrastLoss:F4}");
        Assert.True(cleanScore.Total <= 0.20, $"Clean total mix loss too high: {cleanScore.Total:F4}");

        MixScoreBreakdown dcClippedScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            refMono, dcClippedSidMono, refLeadMono, cleanSidLeadMono, sampleRate);
        Assert.True(
            dcClippedScore.RefRelativeDcAndPeakPenalty > cleanScore.RefRelativeDcAndPeakPenalty + 0.35,
            $"DC+clipped candidate did not trip DC/peak gate: clean={cleanScore.RefRelativeDcAndPeakPenalty:F4}, bad={dcClippedScore.RefRelativeDcAndPeakPenalty:F4}");

        MixScoreBreakdown detunedScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            refMono, detunedSidMono, refLeadMono, detunedSidLeadMono, sampleRate);
        Assert.True(
            detunedScore.ChromaLoss > cleanScore.ChromaLoss + 0.25,
            $"Detuned candidate did not trip chroma gate: clean={cleanScore.ChromaLoss:F4}, bad={detunedScore.ChromaLoss:F4}");

        MixScoreBreakdown muffledScore = SongMixPostOptimizer.ComputeNormalizedMixScoreFromAudio(
            refMono, muffledSidMono, refLeadMono, muffledSidLeadMono, sampleRate);
        Assert.True(
            muffledScore.MultiBandSpectralBalanceLoss > cleanScore.MultiBandSpectralBalanceLoss + 0.25,
            $"Muffled candidate did not trip spectral balance gate: clean={cleanScore.MultiBandSpectralBalanceLoss:F4}, bad={muffledScore.MultiBandSpectralBalanceLoss:F4}");
        Assert.True(
            muffledScore.Erb2DContrastLoss > cleanScore.Erb2DContrastLoss + 0.20,
            $"Muffled candidate did not trip 2D ERB contrast gate: clean={cleanScore.Erb2DContrastLoss:F4}, bad={muffledScore.Erb2DContrastLoss:F4}");
    }

    [Fact]
    public void SidFontBankGate_ZeroNoWaveformLayersAndCascadeSyncPreservesWaveformInvariant()
    {
        var chiffGenomeDry = new SidFontGenomeData
        {
            Ad = 0x08,
            Sr = 0xB6,
            FirstWave = 0xFF,
            GateTimer = Gt2Constants.DefaultGateTimer,
            PtInit = 0x0780,
            WtLoop = 2,
            WtRows =
            [
                new SidFontWtRow(0xF5, 0x19),
                new SidFontWtRow(0x81, 0x00),
                new SidFontWtRow(0x41, 0x00),
            ],
        };

        var chiffGenomeFilt = new SidFontGenomeData
        {
            Ad = 0x09,
            Sr = 0xC6,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            GateTimer = Gt2Constants.DefaultGateTimer,
            PtInit = 0x0800,
            WtLoop = 2,
            WtRows =
            [
                new SidFontWtRow(0xF5, 0x28),
                new SidFontWtRow(0x81, 0x00),
                new SidFontWtRow(0x41, 0x00),
            ],
        };

        var nativeDry = chiffGenomeDry.ToNative();
        var nativeFilt = chiffGenomeFilt.ToNative();
        var fOff = new NativeFilterSpec();
        var fLp = new NativeFilterSpec { FiltEnabled = 1, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x38, FiltRes = 4, FiltVoiceMask = 0x07 };

        var source4x = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = 1,
                Id = "src4x_chiff",
                Name = "Source 4x Chiff",
                Multispeed = 4,
                PrimaryChip = "8580",
                UpdatedUtc = "2026-12-01T10:00:00.0000000Z",
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:073",
                        Name = "Flute Chiff",
                        Category = SidFontCategories.ForGmProgram(73),
                        GmProgram = 73,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = false,
                                        Loss = 0.24f,
                                        Layers = [SidFontLayer.FromNative(in nativeDry, in fOff, "8580")],
                                    },
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = true,
                                        Loss = 0.19f,
                                        Layers = [SidFontLayer.FromNative(in nativeFilt, in fLp, "8580")],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var target1x = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = 1,
                Id = "dst1x_chiff",
                Name = "Target 1x Chiff",
                Multispeed = 1,
                PrimaryChip = "8580",
                UpdatedUtc = "2026-12-01T09:00:00.0000000Z",
            },
            Bank = new SidFontBank(),
        };

        SidFontCascadeSyncResult syncRes = SidFontCascadeSync.SyncFromHigherMultispeed(
            source4x,
            target1x,
            (_, _, tier) => new SidFontCascadeEvalResult(tier.NeedsFilter ? 0.18f : 0.25f, null, new SidFontQualityProfile { FilterResonance = 0f }));

        var (affectedEntries, affectedLayers) = SidFontArchive.CountNoWaveformLayers(syncRes.File.Bank);
        Assert.Equal(0, affectedEntries);
        Assert.Equal(0, affectedLayers);
        Assert.Equal(2, syncRes.Stats.ImportedNewTiers);

        SidFontEntry backported = Assert.Single(syncRes.File.Bank.Entries);
        Assert.All(backported.Cells.SelectMany(c => c.Tiers).SelectMany(t => t.Layers), layer =>
        {
            Assert.NotNull(layer.Genome);
            Assert.Contains(layer.Genome!.WtRows, r => r.Wave == 0x41);
            Assert.False(layer.Genome.WtRows.All(r => r.Wave == 0x81), "Backported melodic layer collapsed to pure 0x81 noise.");
        });
    }

    [Fact]
    public void HardwareGate_OptionalGt2Reloc_ProducesValidPsidWhenToolPresent()
    {
        string tmpDir = CreateTempDir("s4_reloc");
        try
        {
            string midPath = Path.Combine(tmpDir, "reloc_gate.mid");
            string sfPath = Path.Combine(tmpDir, "reloc_pack.sidfont");
            string sngPath = Path.Combine(tmpDir, "reloc_gate.sng");
            File.WriteAllBytes(midPath, BuildRealisticMultiTrackMidi());
            SidFontArchive.Save(sfPath, BuildCleanSyntheticSidFont(multispeed: 1));

            string resolvedReloc = ExternalTools.ResolveExecutable(null, "GT2RELOC", "gt2reloc", MidiParser.Gt2RelocExe);
            bool hasGt2Reloc = File.Exists(resolvedReloc);

            ConversionResult res = new ConversionPipeline().Convert(
                new ConversionOptions
                {
                    MidiPath = midPath,
                    SngPath = sngPath,
                    SidFontPath = sfPath,
                    NumSids = 1,
                    Multispeed = 1,
                    SidModel = SidChipModel.Mos8580,
                    Autotune = true,
                    Accompany = AccompanimentMode.Off,
                },
                _ => { },
                TestContext.Current.CancellationToken);

            Assert.True(File.Exists(res.SngPath));
            byte[] sngBytes = File.ReadAllBytes(res.SngPath);
            Assert.Equal("GTS5", Encoding.ASCII.GetString(sngBytes, 0, 4));
            ParsedSngSong parsed = SngReader.ReadFile(res.SngPath);
            Assert.Empty(TablePruner.Validate6502Tables(parsed.Tables, parsed.Instruments, throwOnNoWaveform: true));

            if (hasGt2Reloc)
            {
                Assert.True(res.RelocSucceeded, "Expected gt2reloc relocation to succeed when tool is present.");
                Assert.NotNull(res.SidPath);
                Assert.True(File.Exists(res.SidPath));
                byte[] sidBytes = File.ReadAllBytes(res.SidPath!);
                Assert.True(sidBytes.Length > Gt2Constants.PsidHeaderMinBytes, $"PSID output too small: {sidBytes.Length} B.");
                string magic = Encoding.ASCII.GetString(sidBytes, 0, 4);
                Assert.True(magic is "PSID" or "RSID", $"Unexpected SID magic '{magic}'.");
            }
            else
            {
                Assert.False(res.RelocSucceeded);
            }
        }
        finally
        {
            TryDeleteDir(tmpDir);
        }
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cf_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup locks.
        }
    }

    private static byte[] BuildRealisticMultiTrackMidi()
    {
        // SMF Format 1, 4 tracks (melody + bass + chords + Ch9 drums), division 480, 8 bars @ 120 BPM (4/4).
        static void WriteVarLen(List<byte> dst, int val)
        {
            uint v = (uint)val;
            var stack = new Stack<byte>();
            stack.Push((byte)(v & 0x7F));
            while ((v >>= 7) > 0)
                stack.Push((byte)((v & 0x7F) | 0x80));
            while (stack.Count > 0)
                dst.Add(stack.Pop());
        }

        static byte[] WrapTrack(List<byte> trk)
        {
            var chunk = new List<byte>(trk.Count + 8);
            chunk.AddRange("MTrk"u8);
            int len = trk.Count;
            chunk.Add((byte)((len >> 24) & 0xFF));
            chunk.Add((byte)((len >> 16) & 0xFF));
            chunk.Add((byte)((len >> 8) & 0xFF));
            chunk.Add((byte)(len & 0xFF));
            chunk.AddRange(trk);
            return chunk.ToArray();
        }

        // Track 0: Tempo + TimeSig + Melody (Ch0, Prog 73 Flute)
        var t0 = new List<byte>();
        t0.AddRange([0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20]); // 120 BPM
        t0.AddRange([0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08]); // 4/4
        t0.AddRange([0x00, 0xC0, 73]);
        byte[] melBar = [72, 74, 76, 79, 76, 74, 72, 74];
        for (int bar = 0; bar < 8; bar++)
        {
            byte p = melBar[bar];
            byte p2 = (byte)(p + 2);
            WriteVarLen(t0, 0); t0.AddRange([0x90, p, 100]);
            WriteVarLen(t0, 960); t0.AddRange([0x80, p, 0]);
            WriteVarLen(t0, 0); t0.AddRange([0x90, p2, 96]);
            WriteVarLen(t0, 960); t0.AddRange([0x80, p2, 0]);
        }
        t0.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        // Track 1: Bass (Ch1, Prog 33 Finger Bass)
        var t1 = new List<byte>();
        t1.AddRange([0x00, 0xC1, 33]);
        byte[] bassRoots = [36, 43, 45, 41, 36, 43, 41, 43];
        for (int bar = 0; bar < 8; bar++)
        {
            byte r = bassRoots[bar];
            for (int beat = 0; beat < 4; beat++)
            {
                int delta = (bar == 0 && beat == 0) ? 0 : 60;
                WriteVarLen(t1, delta); t1.AddRange([0x91, r, 104]);
                WriteVarLen(t1, 420); t1.AddRange([0x81, r, 0]);
            }
        }
        t1.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        // Track 2: Chord Accompaniment (Ch2, Prog 48 Strings)
        var t2 = new List<byte>();
        t2.AddRange([0x00, 0xC2, 48]);
        byte[] chordRoots = [60, 55, 57, 53, 60, 55, 53, 55];
        for (int bar = 0; bar < 8; bar++)
        {
            byte r = chordRoots[bar];
            byte third = (byte)(r + 4);
            byte fifth = (byte)(r + 7);
            WriteVarLen(t2, 0); t2.AddRange([0x92, r, 78]);
            WriteVarLen(t2, 0); t2.AddRange([0x92, third, 76]);
            WriteVarLen(t2, 0); t2.AddRange([0x92, fifth, 76]);
            WriteVarLen(t2, 1920); t2.AddRange([0x82, r, 0]);
            WriteVarLen(t2, 0); t2.AddRange([0x82, third, 0]);
            WriteVarLen(t2, 0); t2.AddRange([0x82, fifth, 0]);
        }
        t2.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        // Track 3: Percussion (Ch9: Kick 36, Snare 38, Closed Hi-Hat 42)
        var t3 = new List<byte>();
        for (int bar = 0; bar < 8; bar++)
        {
            // Beat 1: Kick + Hat
            WriteVarLen(t3, 0); t3.AddRange([0x99, 36, 112]);
            WriteVarLen(t3, 0); t3.AddRange([0x99, 42, 84]);
            WriteVarLen(t3, 240); t3.AddRange([0x89, 36, 0]);
            WriteVarLen(t3, 0); t3.AddRange([0x89, 42, 0]);
            // Beat 2: Snare
            WriteVarLen(t3, 240); t3.AddRange([0x99, 38, 104]);
            WriteVarLen(t3, 240); t3.AddRange([0x89, 38, 0]);
            // Beat 3: Kick
            WriteVarLen(t3, 240); t3.AddRange([0x99, 36, 108]);
            WriteVarLen(t3, 240); t3.AddRange([0x89, 36, 0]);
            // Beat 4: Snare + Hat
            WriteVarLen(t3, 240); t3.AddRange([0x99, 38, 102]);
            WriteVarLen(t3, 0); t3.AddRange([0x99, 42, 84]);
            WriteVarLen(t3, 240); t3.AddRange([0x89, 38, 0]);
            WriteVarLen(t3, 0); t3.AddRange([0x89, 42, 0]);
            WriteVarLen(t3, 240);
            t3.AddRange([0xB9, 0x07, 100]); // align bar boundary at 1920 ticks
        }
        t3.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x01, 0x00, 0x04, 0x01, 0xE0]); // Format 1, 4 tracks, div 480
        midi.AddRange(WrapTrack(t0));
        midi.AddRange(WrapTrack(t1));
        midi.AddRange(WrapTrack(t2));
        midi.AddRange(WrapTrack(t3));
        return midi.ToArray();
    }

    private static SidFontFile BuildCleanSyntheticSidFont(int multispeed)
    {
        static SidFontTier MakeDryTier(byte ad, byte sr, byte wave, ushort ptInit, float loss)
        {
            var g = new SidFontGenomeData
            {
                Ad = ad,
                Sr = sr,
                FirstWave = Gt2Constants.FirstWaveTestGate,
                GateTimer = Gt2Constants.DefaultGateTimer,
                PtInit = ptInit,
                WtLoop = 0,
                WtRows = [new SidFontWtRow(wave, 0x00)],
            };
            var nativeG = g.ToNative();
            var fDry = new NativeFilterSpec();
            var layer = SidFontLayer.FromNative(in nativeG, in fDry, "8580");
            return new SidFontTier
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = loss,
                LoudnessDb = -22.0f,
                TableCost = layer.ComputeTableCost(),
                Layers = [layer],
            };
        }

        static SidFontTier MakeFilteredTier(byte ad, byte sr, byte wave, ushort ptInit, byte mode, byte cutoff, byte res, float loss)
        {
            var g = new SidFontGenomeData
            {
                Ad = ad,
                Sr = sr,
                FirstWave = Gt2Constants.FirstWaveTestGate,
                GateTimer = Gt2Constants.DefaultGateTimer,
                PtInit = ptInit,
                WtLoop = 0,
                WtRows = [new SidFontWtRow(wave, 0x00)],
            };
            var nativeG = g.ToNative();
            var fSpec = new NativeFilterSpec
            {
                FiltEnabled = 1,
                FiltMode = mode,
                FiltCutoff = cutoff,
                FiltRes = res,
                FiltVoiceMask = 0x07,
            };
            var layer = SidFontLayer.FromNative(in nativeG, in fSpec, "8580");
            return new SidFontTier
            {
                Kind = SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = loss,
                LoudnessDb = -22.0f,
                TableCost = layer.ComputeTableCost(),
                Layers = [layer],
            };
        }

        static SidFontEntry MakeMelodicEntry(int gmProg, string name, byte ad, byte sr, byte wave, ushort ptInit, byte cutoff)
        {
            var dry = MakeDryTier(ad, sr, wave, ptInit, loss: 0.28f);
            var filt = MakeFilteredTier(ad, sr, wave, ptInit, Gt2Constants.FilterLp, cutoff, res: 2, loss: 0.22f);
            return new SidFontEntry
            {
                Id = $"gm:{gmProg:D3}",
                Name = name,
                Category = SidFontCategories.ForGmProgram(gmProg),
                GmProgram = gmProg,
                Cells =
                [
                    new SidFontCell
                    {
                        Register = "mid",
                        Duration = "long",
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        LoudnessDb = -22.0f,
                        Tiers = [dry, filt],
                    },
                ],
            };
        }

        static SidFontEntry MakeDrumEntry(int percNote, string name, byte ad, byte sr, byte wave, byte cutoff)
        {
            var dry = MakeDryTier(ad, sr, wave, ptInit: 0x0400, loss: 0.26f);
            var filt = MakeFilteredTier(ad, sr, wave, ptInit: 0x0400, Gt2Constants.FilterHp, cutoff, res: 3, loss: 0.21f);
            return new SidFontEntry
            {
                Id = $"perc:{percNote}",
                Name = name,
                Category = SidFontCategories.Drums,
                GmPercNote = percNote,
                Cells =
                [
                    new SidFontCell
                    {
                        Register = "any",
                        Duration = "short",
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        LoudnessDb = -22.0f,
                        Tiers = [dry, filt],
                    },
                ],
            };
        }

        return new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = 1,
                Id = "stage4_gate_8580",
                Name = "Stage 4 Gate Pack",
                Multispeed = multispeed,
                PrimaryChip = "8580",
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    MakeMelodicEntry(73, "GateFlute", ad: 0x25, sr: 0x76, wave: 0x41, ptInit: 0x0700, cutoff: 0x48),
                    MakeMelodicEntry(33, "GateBass", ad: 0x15, sr: 0x75, wave: 0x21, ptInit: 0x0800, cutoff: 0x2C),
                    MakeMelodicEntry(48, "GateStrings", ad: 0x35, sr: 0x76, wave: 0x41, ptInit: 0x0600, cutoff: 0x3C),
                    MakeDrumEntry(36, "Kick", ad: 0x05, sr: 0x32, wave: 0x11, cutoff: 0x20),
                    MakeDrumEntry(38, "Snare", ad: 0x06, sr: 0x43, wave: 0x81, cutoff: 0x80),
                    MakeDrumEntry(42, "ClosedHat", ad: 0x04, sr: 0x21, wave: 0x81, cutoff: 0xB8),
                ],
            },
        };
    }

    private static (int FirstRow, int LastActiveRow) FindActiveNoteRowSpan(ParsedSngSong sng)
    {
        int first = int.MaxValue;
        int last = 0;
        for (int ch = 0; ch < sng.ExpandedRows.Length; ch++)
        {
            for (int r = 0; r < sng.TotalRows; r++)
            {
                byte note = sng.ExpandedRows[ch][r].Note;
                if (note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                {
                    if (r < first) first = r;
                    if (r > last) last = r;
                }
            }
        }
        return first == int.MaxValue ? (0, Math.Max(0, sng.TotalRows - 1)) : (first, last);
    }

    private static float[] RenderSngToMonoPcm(
        ParsedSngSong sng,
        double[] rowTimes,
        string sidModel,
        out uint sampleRate)
    {
        sampleRate = 44100;
        int numSids = Math.Clamp(sng.NumSids, 1, 3);
        int numCh = numSids * 3;
        var flatRows = new NativeTrackerPreviewRow[numCh * sng.TotalRows];
        for (int c = 0; c < numCh && c < sng.ExpandedRows.Length; c++)
        {
            for (int r = 0; r < sng.TotalRows; r++)
            {
                TrackerRow cell = sng.ExpandedRows[c][r];
                flatRows[c * sng.TotalRows + r] = new NativeTrackerPreviewRow
                {
                    Note = cell.Note,
                    Inst = cell.Inst,
                    Cmd = cell.Cmd,
                    Data = cell.Data,
                };
            }
        }

        var insts = new NativeTrackerPreviewInst[sng.Instruments.Count];
        for (int i = 0; i < sng.Instruments.Count; i++)
        {
            InstrumentDef ins = sng.Instruments[i];
            insts[i] = new NativeTrackerPreviewInst
            {
                Ad = ins.Ad,
                Sr = ins.Sr,
                GateTimer = ins.GateTimer,
                FirstWave = ins.FirstWave,
                WtPtr = (ushort)Math.Clamp(ins.WtPtr, 0, ushort.MaxValue),
                PtPtr = (ushort)Math.Clamp(ins.PtPtr, 0, ushort.MaxValue),
                FtPtr = (ushort)Math.Clamp(ins.FtPtr, 0, ushort.MaxValue),
                StPtr = (ushort)Math.Clamp(ins.StPtr, 0, ushort.MaxValue),
            };
        }

        byte[] chipIs6581 = new byte[numSids];
        if (sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase))
            Array.Fill(chipIs6581, (byte)1);

        NativeDsp.chipforge_audio_stop();
        NativeDsp.chipforge_audio_set_vice_stereo((byte)(numSids > 1 ? 1 : 0));
        ulong totalFrames = NativeDsp.LoadSidPreviewChipsProgressive(
            (uint)numSids,
            Math.Max(0, sng.DetectedMultispeed),
            sampleRate,
            0,
            chipIs6581,
            sng.TotalRows,
            rowTimes,
            flatRows,
            insts,
            CollectionsMarshal.AsSpan(sng.Tables.WtL),
            CollectionsMarshal.AsSpan(sng.Tables.WtR),
            CollectionsMarshal.AsSpan(sng.Tables.PtL),
            CollectionsMarshal.AsSpan(sng.Tables.PtR),
            CollectionsMarshal.AsSpan(sng.Tables.FtL),
            CollectionsMarshal.AsSpan(sng.Tables.FtR),
            CollectionsMarshal.AsSpan(sng.Tables.StL),
            CollectionsMarshal.AsSpan(sng.Tables.StR),
            sng.IsNtsc);

        if (totalFrames == 0)
            return [];

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 30000)
        {
            NativeDsp.chipforge_audio_status(out _, out nuint tot, out _, out _);
            nuint buffered = NativeDsp.chipforge_audio_buffered_frames();
            if (tot > 0 && buffered >= tot)
                break;
            Thread.Sleep(25);
        }

        string tmpWav = Path.Combine(Path.GetTempPath(), $"cf_s4_render_{Guid.NewGuid():N}.wav");
        try
        {
            if (NativeDsp.chipforge_audio_export_wav(tmpWav) == 0 || !File.Exists(tmpWav))
                return [];
            return ReadWavMono(tmpWav);
        }
        finally
        {
            NativeDsp.chipforge_audio_stop();
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }

    private static float[] ReadWavMono(string wavPath)
    {
        byte[] bytes = File.ReadAllBytes(wavPath);
        if (bytes.Length < 44)
            return [];

        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22, 2));
        ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(34, 2));
        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            pos += 8;
            if (chunkId == 0x64617461) // "data"
            {
                int avail = Math.Min(chunkSize, bytes.Length - pos);
                int ch = Math.Max(1, (int)channels);
                if (bitsPerSample == 16)
                {
                    int frames = avail / (2 * ch);
                    var mono = new float[frames];
                    for (int f = 0; f < frames; f++)
                    {
                        double sum = 0.0;
                        for (int c = 0; c < ch; c++)
                            sum += BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(pos + (f * ch + c) * 2, 2)) / 32768.0;
                        mono[f] = (float)(sum / ch);
                    }
                    return mono;
                }
                if (bitsPerSample == 32)
                {
                    int frames = avail / (4 * ch);
                    var mono = new float[frames];
                    for (int f = 0; f < frames; f++)
                    {
                        double sum = 0.0;
                        for (int c = 0; c < ch; c++)
                            sum += BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(pos + (f * ch + c) * 4, 4));
                        mono[f] = (float)(sum / ch);
                    }
                    return mono;
                }
                break;
            }
            pos += Math.Max(0, chunkSize);
        }
        return [];
    }
}
