using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class SidFontWorkflowTests : IDisposable
{
    private readonly string _tempDir;

    public SidFontWorkflowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Midi2Sid_SidFontGuiTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup failures.
        }
    }

    [AvaloniaFact]
    public void LoadPack_PopulatesMatrixDeduplicatesTiersAndUpdatesInPlace()
    {
        using var _ = new SettingsBackupScope();
        string sidFontPath = Path.Combine(_tempDir, "synthetic_test.sidfont");
        SidFontArchive.Save(sidFontPath, BuildSyntheticPack());

        var win = new MainWindow();
        win.ViewModel.ThemeIndex = 0;
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.SidFont;
            vm.SidFont.LoadPackFile(sidFontPath, append: false);
            Dispatcher.UIThread.RunJobs();

            var sf = vm.SidFont;
            Assert.True(sf.HasPacks);
            Assert.Equal("", sf.ErrorMessage);
            Assert.Equal(9, sf.SamplerMatrixCells.Count);
            Assert.All(sf.SamplerMatrixCells, cell => Assert.Equal(6, cell.Quads.Count));
            Assert.Equal(54, sf.SamplerMatrixCells.Sum(c => c.Quads.Count));

            // Ensure Piano is initially selected
            var allEntries = sf.CategoryGroups.SelectMany(g => g.Entries).ToList();
            var pianoItem = Assert.Single(allEntries, e => e.Id == "gm:000");
            var drumItem = Assert.Single(allEntries, e => e.Id == "perc:35");
            sf.SelectEntry(pianoItem);
            Dispatcher.UIThread.RunJobs();

            Assert.True(pianoItem.IsSelected);
            Assert.False(drumItem.IsSelected);

            // Check exact, aliased, and unbuilt fallback cells in the 54-quad matrix
            SidFontQuadCell FindQuad(string reg, string vel, string dur, string art)
            {
                int ri = Array.IndexOf(sf.RegisterOptions, reg);
                int vi = Array.IndexOf(sf.VelocityOptions, vel);
                int di = Array.IndexOf(sf.DurationOptions, dur);
                int ai = Array.IndexOf(sf.ArticulationOptions, art);
                return sf.SamplerMatrixCells
                    .SelectMany(c => c.Quads)
                    .Single(q => q.RegisterIndex == ri && q.VelocityIndex == vi && q.DurationIndex == di && q.ArticulationIndex == ai);
            }

            var qShort = FindQuad("mid", "mid", "short", "retrigger");
            var qLong = FindQuad("mid", "mid", "long", "retrigger");
            var qSust = FindQuad("mid", "mid", "sustained", "retrigger");
            var qLegatoAlias = FindQuad("mid", "mid", "long", "legato");
            var qUnbuilt = FindQuad("low", "soft", "short", "retrigger");

            Assert.True(qShort.IsExact);
            Assert.True(qLong.IsExact);
            Assert.True(qSust.IsExact);

            Assert.False(qLegatoAlias.IsExact);
            Assert.True(qLegatoAlias.IsAlias);
            Assert.Equal(0.18f.ToString("F2", Loc.Instance.CurrentCulture), qLegatoAlias.MainText);

            Assert.False(qUnbuilt.IsExact);
            Assert.Equal("·", qUnbuilt.MainText);

            // Verify tier card counts and duplicate dry_1v (8580 + 6581) deduplication
            Assert.Equal(4, sf.SingleSid1vCards.Count);
            Assert.Equal(2, sf.SingleSidMultiVCards.Count);
            Assert.Equal(4, sf.MultiSidStereoCards.Count);
            Assert.Equal(10, sf.TierCards.Count);

            var dry1vCard = Assert.Single(sf.SingleSid1vCards, c => c.Kind == SidFontTierKinds.Dry1v);
            Assert.True(dry1vCard.IsStored);
            Assert.NotNull(dry1vCard.EffectiveTier);
            Assert.Contains("8580", dry1vCard.EffectiveTier!.Chips);

            // Capture object references to verify in-place updates on quadrant click
            var matrixRefsBefore = sf.SamplerMatrixCells.ToList();
            var quadRefsBefore = sf.SamplerMatrixCells.SelectMany(c => c.Quads).ToList();
            var tierCardRefsBefore = sf.TierCards.ToList();

            // Click mid/long/mid/legato (aliased quad)
            sf.SelectSamplerQuad(registerIndex: 1, velocityIndex: 1, durationIndex: 1, articulationIndex: 1, audition: false);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(matrixRefsBefore.Count, sf.SamplerMatrixCells.Count);
            for (int i = 0; i < matrixRefsBefore.Count; i++)
                Assert.Same(matrixRefsBefore[i], sf.SamplerMatrixCells[i]);

            var quadRefsAfter = sf.SamplerMatrixCells.SelectMany(c => c.Quads).ToList();
            Assert.Equal(quadRefsBefore.Count, quadRefsAfter.Count);
            for (int i = 0; i < quadRefsBefore.Count; i++)
                Assert.Same(quadRefsBefore[i], quadRefsAfter[i]);

            Assert.Equal(tierCardRefsBefore.Count, sf.TierCards.Count);
            for (int i = 0; i < tierCardRefsBefore.Count; i++)
                Assert.Same(tierCardRefsBefore[i], sf.TierCards[i]);

            Assert.True(qLegatoAlias.IsSelected);
            Assert.Contains("AL →", sf.ActiveCellSummary);

            // Switch SelectedEntry to Drum entry (Loss 1.10f <= DrumVeryCloseMax 1.60f -> VeryClose emerald green for drums, Compromise for melodic)
            sf.SelectEntry(drumItem);
            Dispatcher.UIThread.RunJobs();

            Assert.True(drumItem.IsSelected);
            Assert.False(pianoItem.IsSelected);

            var drumExactQuad = FindQuad("mid", "mid", "short", "retrigger");
            Assert.True(drumExactQuad.IsExact);
            var drumDryCard = Assert.Single(sf.SingleSid1vCards, c => c.Kind == SidFontTierKinds.Dry1v);
            Assert.True(drumDryCard.IsStored);
            Assert.Equal(Color.Parse("#10B981"), ExtractBrushColor(drumDryCard.AccentBrush));
            Assert.Equal(Color.Parse("#10B981"), ExtractBrushColor(drumExactQuad.AccentBrush));

            // Verify audition methods guard and execute safely without throwing
            sf.AuditionSingleNote();
            sf.AuditionTestMelody();
            Dispatcher.UIThread.RunJobs();
            sf.StopAudition();

            // Also verify null-tier guard safety after ClearPacks
            sf.ClearPacks();
            sf.AuditionSingleNote();
            sf.AuditionTestMelody();
            Dispatcher.UIThread.RunJobs();

            Assert.False(sf.HasPacks);
            Assert.Empty(sf.LoadedPacks);
            Assert.Null(sf.SelectedEntry);
            Assert.Null(sf.ActiveTier);
        }
        finally
        {
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ExportImportInsRoundtrip_AndSameChip2VRingModDisplay()
    {
        using var _ = new SettingsBackupScope();
        string sidFontPath = Path.Combine(_tempDir, "ringmod_ins_test.sidfont");
        string insPath = Path.Combine(_tempDir, "exported_layer.ins");
        SidFontArchive.Save(sidFontPath, BuildPackWithRingMod2V());

        var win = new MainWindow();
        win.ViewModel.ThemeIndex = 0;
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.SidFont;
            var sf = vm.SidFont;
            sf.LoadPackFile(sidFontPath, append: false);
            Dispatcher.UIThread.RunJobs();

            Assert.True(sf.HasPacks);
            var ringEntry = sf.CategoryGroups.SelectMany(g => g.Entries).Single(e => e.Id == "gm:080");
            sf.SelectEntry(ringEntry);
            sf.SelectTierCard(SidFontTierKinds.SameChip2v);
            Dispatcher.UIThread.RunJobs();

            // Verify Same-Chip 2V Ring-Mod/Sync details
            var sameChip2vCard = Assert.Single(sf.SingleSidMultiVCards, c => c.Kind == SidFontTierKinds.SameChip2v);
            Assert.True(sameChip2vCard.IsStored);
            Assert.Contains("RM", sameChip2vCard.LayerSummary);
            Assert.Single(sf.LayerDetails);
            Assert.Contains("Ring-Mod", sf.LayerDetails[0].Title);
            Assert.Contains("RingMod", sf.LayerDetails[0].WavetableText);
            Assert.True(sf.LayerDetails[0].HasSecondaryVoice);
            Assert.True(
                sf.LayerDetails[0].SecondaryVoiceDetail.Contains("1.50", StringComparison.Ordinal)
                || sf.LayerDetails[0].SecondaryVoiceDetail.Contains("1,50", StringComparison.Ordinal),
                $"Expected formatted RingMod ratio 1.50 / 1,50 in '{sf.LayerDetails[0].SecondaryVoiceDetail}'.");

            // Export active layer to .ins and re-import as user_locked overlay
            sf.ExportLayerToIns(insPath, layerIndex: 0);
            Assert.True(File.Exists(insPath));

            sf.ImportInsIntoUserOverlay(insPath);
            Dispatcher.UIThread.RunJobs();

            Assert.NotNull(sf.SelectedEntry);
            Assert.True(sf.SelectedEntry!.UserLocked);
            Assert.Contains(sf.CategoryGroups.SelectMany(g => g.Entries), e => e.UserLocked);
        }
        finally
        {
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static SidFontFile BuildPackWithRingMod2V()
    {
        var ringLayer = new SidFontLayer
        {
            Chip = "8580",
            LayerVol = 15,
            Genome = new SidFontGenomeData
            {
                Ad = 0x18,
                Sr = 0xA6,
                PtInit = 0x0800,
                RingModRatio = 1.498f,
                WtRows = [new SidFontWtRow(0x15, 0x00)], // Triangle + RingMod
            },
        };

        var entry = new SidFontEntry
        {
            Id = "gm:080",
            Name = "Lead 1 (square)",
            Category = SidFontCategories.ForGmProgram(80),
            GmProgram = 80,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = -1.2f,
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = SidFontTierKinds.SameChip2v,
                            Voices = 2,
                            Chips = ["8580"],
                            NeedsFilter = false,
                            Loss = 0.17f,
                            TableCost = new SidFontTableCost { WtRows = 1, PtRows = 0, FtRows = 0 },
                            Layers = [ringLayer],
                        },
                    ],
                },
            ],
        };

        return new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "ringmod_test_pack",
                Name = "RingMod Test Pack",
                Author = "GuiTest",
                Version = "1.0.0",
                PrimaryChip = "8580",
                Multispeed = 1,
                SupportedChipProfiles = [["8580"]],
            },
            Bank = new SidFontBank { Entries = [entry] },
            Visuals = [],
        };
    }

    private static Color GetBrushColor(string resourceKey, string fallbackHex)
    {
        if (Avalonia.Application.Current is { } app
            && Avalonia.Controls.ResourceNodeExtensions.TryFindResource(app, resourceKey, out var res)
            && res is IBrush b)
        {
            return ExtractBrushColor(b);
        }
        return Color.Parse(fallbackHex);
    }

    private static Color ExtractBrushColor(IBrush brush) =>
        brush is ISolidColorBrush solid ? solid.Color : default;

    private static SidFontFile BuildSyntheticPack()
    {
        SidFontLayer MakeLayer(string chip, bool withFilter) => new()
        {
            Chip = chip,
            LayerVol = 15,
            Genome = new SidFontGenomeData
            {
                Ad = 0x19,
                Sr = 0xA4,
                PtInit = 0x0640,
                WtRows = [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0x40, 0x0C)],
            },
            Filter = withFilter
                ? new SidFontFilterData
                {
                    Enabled = 1,
                    Mode = Gt2Constants.FilterLp,
                    Cutoff = 0x78,
                    Res = 6,
                    VoiceMask = 0x01,
                }
                : null,
        };

        SidFontTier MakeTier(string kind, string chip, bool withFilter, float loss)
        {
            var layer = MakeLayer(chip, withFilter);
            return new SidFontTier
            {
                Kind = kind,
                Voices = 1,
                Chips = [chip],
                NeedsFilter = withFilter,
                Loss = loss,
                LossBreakdown = new SidFontLossBreakdown { Erb = loss * 0.5f, Env = loss * 0.3f, Vib = 0.01f, Chroma = loss * 0.1f, Click = 0.01f },
                TableCost = new SidFontTableCost { WtRows = 2, PtRows = 1, FtRows = withFilter ? 1 : 0 },
                Layers = [layer],
            };
        }

        var pianoEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            Category = SidFontCategories.ForGmProgram(0),
            GmProgram = 0,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = -2.0f,
                    Tiers =
                    [
                        MakeTier(SidFontTierKinds.Dry1v, "8580", withFilter: false, loss: 0.19f),
                        MakeTier(SidFontTierKinds.Filtered1v, "8580", withFilter: true, loss: 0.14f),
                    ],
                },
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = -1.5f,
                    Tiers =
                    [
                        // Duplicate dry_1v (8580 + 6581) to verify deduplication prefers PrimaryChip 8580
                        MakeTier(SidFontTierKinds.Dry1v, "6581", withFilter: false, loss: 0.12f),
                        MakeTier(SidFontTierKinds.Dry1v, "8580", withFilter: false, loss: 0.18f),
                        MakeTier(SidFontTierKinds.Filtered1v, "8580", withFilter: true, loss: 0.13f),
                    ],
                },
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "sustained",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = -1.8f,
                    Tiers =
                    [
                        MakeTier(SidFontTierKinds.Dry1v, "8580", withFilter: false, loss: 0.20f),
                        MakeTier(SidFontTierKinds.Filtered1v, "8580", withFilter: true, loss: 0.16f),
                    ],
                },
            ],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/long/mid/legato"] = new SidFontCellAlias
                {
                    Target = "mid/long/mid/retrigger",
                    Reason = "legato_identical",
                    EvalLoss = 0.18f,
                },
            },
        };

        var drumEntry = new SidFontEntry
        {
            Id = "perc:35",
            Name = "Acoustic Bass Drum",
            Category = SidFontCategories.Drums,
            GmPercNote = 35,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = -0.5f,
                    Tiers =
                    [
                        MakeTier(SidFontTierKinds.Dry1v, "8580", withFilter: false, loss: 1.10f),
                    ],
                },
            ],
        };

        return new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "gui_test_pack",
                Name = "GUI Test Pack",
                Author = "GuiTest",
                Version = "1.0.0",
                PrimaryChip = "8580",
                Multispeed = 1,
                SupportedChipProfiles = [["8580"]],
            },
            Bank = new SidFontBank
            {
                Entries = [pianoEntry, drumEntry],
            },
            Visuals = [],
        };
    }

    [AvaloniaFact]
    public void DeviationHelperAndForgeAutoTrainerMode_WorkAndFilterCorrectly()
    {
        var entry = new SidFontEntry
        {
            Id = "gm_000",
            Name = "Acoustic Grand Piano",
            Category = "Piano",
            GmProgram = 0,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger",
                    Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.40f }],
                },
                new SidFontCell
                {
                    Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger",
                    Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 0.50f }],
                },
                new SidFontCell
                {
                    Register = "high", Duration = "long", VelocityBand = "mid", Articulation = "retrigger",
                    Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Loss = 1.30f }],
                },
            ],
            Aliases = new Dictionary<string, SidFontCellAlias>
            {
                ["mid/sustained/mid/retrigger"] = new SidFontCellAlias
                {
                    Target = "mid/long/mid/retrigger",
                    Reason = "non_sustaining",
                    EvalLoss = 1.15f,
                    DeltaLoss = 0.75f,
                },
            },
        };

        float? median = SidFontDeviationHelper.ComputeEntryMedianLoss(entry);
        Assert.NotNull(median);
        Assert.Equal(0.50f, median!.Value, 3);

        float highOutlier = SidFontDeviationHelper.ComputeOutlierDeviation(entry, entry.Cells[2], median);
        Assert.Equal(0.80f, highOutlier, 3);

        float aliasDev = SidFontDeviationHelper.ComputeAliasDeviation(entry, entry.Aliases!["mid/sustained/mid/retrigger"]);
        Assert.Equal(0.75f, aliasDev, 3);

        var entryWithMatrix = entry with
        {
            CrossEvalMatrix = new Dictionary<string, Dictionary<string, float>>
            {
                ["mid/long/mid/retrigger"] = new Dictionary<string, float>
                {
                    ["mid/long/mid/retrigger"] = 0.40f,
                    ["low/long/mid/retrigger"] = 1.45f,
                },
            },
        };
        var (crossLoss, crossDelta) = SidFontDeviationHelper.ComputeCrossMatrixForTarget(entryWithMatrix, "low/long/mid/retrigger", median);
        Assert.NotNull(crossLoss);
        Assert.Equal(1.45f, crossLoss!.Value, 3);
        Assert.Equal(0.95f, crossDelta, 3);
        float missingDev = SidFontDeviationHelper.ComputeCellDeviation(
            entryWithMatrix, null, null, SidFontDeviationHelper.MetricMax, median, "low/long/mid/retrigger");
        Assert.Equal(0.95f, missingDev, 3);

        using var _ = new SettingsBackupScope();
        string sidFontPath = Path.Combine(_tempDir, "dev_test.sidfont");
        SidFontArchive.Save(sidFontPath, new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "dev_test",
                Name = "Deviation Test",
                PrimaryChip = "8580",
                Multispeed = 1,
                SupportedChipProfiles = [["8580"]],
            },
            Bank = new SidFontBank { Entries = [entry] },
            Visuals = [],
        });

        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.SidFont;
            vm.SidFont.LoadPackFile(sidFontPath, append: false);
            Dispatcher.UIThread.RunJobs();

            var forge = vm.Forge;
            forge.ShowFullBankCommand.Execute(null);
            forge.ProgramFilterText = "";
            forge.IncludeMelodic = true;
            forge.RegMid = true;
            forge.RegHigh = true;
            forge.DurLong = true;
            forge.DurSustained = true;
            forge.VelMid = true;
            forge.IsAutoTrainerMode = true;
            Assert.True(forge.ShowDeviationFilter);
            forge.DeviationMinText = "0.60";
            forge.DeviationMetricIndex = SidFontDeviationHelper.MetricMax;
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("2 / 4", forge.FilterMatchSummary);

            forge.DeviationMetricIndex = SidFontDeviationHelper.MetricAliasOnly;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("1 / 4", forge.FilterMatchSummary);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task MidiTrackSidFontAndSynthCustomization_SurvivePreviewRenderAndPlayback()
    {
        using var _ = new SettingsBackupScope();
        string sidFontPath = Path.Combine(_tempDir, "workflow_test.sidfont");
        var pack = BuildSyntheticPack();
        var updatedEntry0Cells = new List<SidFontCell>(pack.Bank.Entries[0].Cells.Count);
        foreach (var cell in pack.Bank.Entries[0].Cells)
        {
            if (cell.Tiers.Count == 0 || cell.Tiers[0].Layers.Count == 0)
            {
                updatedEntry0Cells.Add(cell);
                continue;
            }
            var cross2vLayer0 = cell.Tiers[0].Layers[0];
            var cross2vLayer1 = cross2vLayer0 with { DetuneCents = 6f, LayerVol = 13 };
            updatedEntry0Cells.Add(cell with
            {
                Tiers =
                [
                    .. cell.Tiers,
                    new SidFontTier
                    {
                        Kind = SidFontTierKinds.CrossSid2v,
                        Voices = 2,
                        Chips = ["8580", "8580"],
                        NeedsFilter = true,
                        Loss = 0.08f,
                        Layers = [cross2vLayer0, cross2vLayer1],
                    },
                ],
            });
        }
        pack.Bank.Entries[0] = pack.Bank.Entries[0] with { Cells = updatedEntry0Cells };
        pack.Bank.Entries.Add(new SidFontEntry
        {
            Id = "gm:040",
            Name = "Violin",
            Category = SidFontCategories.ForGmProgram(40),
            GmProgram = 40,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    LoudnessDb = -1.0f,
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = SidFontTierKinds.Dry1v,
                            Voices = 1,
                            Chips = ["8580"],
                            NeedsFilter = false,
                            Loss = 0.20f,
                            Layers = [pack.Bank.Entries[0].Cells[0].Tiers[0].Layers[0]],
                        },
                    ],
                },
            ],
        });
        SidFontArchive.Save(sidFontPath, pack);

        string midiPath = Path.Combine(_tempDir, "two_track.mid");
        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0, 0, 0, 6, 0, 1, 0, 3, 0x01, 0xE0]);
        void AddTrack(params byte[] evBytes)
        {
            midi.AddRange("MTrk"u8);
            int len = evBytes.Length + 4;
            midi.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            midi.AddRange(evBytes);
            midi.AddRange([0x00, 0xFF, 0x2F, 0x00]);
        }
        AddTrack(0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20);
        AddTrack(0x00, 0xC0, 40, 0x00, 0x90, 69, 100, 0x83, 0x60, 0x80, 69, 0);
        AddTrack(0x00, 0xC1, 68, 0x00, 0x91, 64, 96, 0x83, 0x60, 0x81, 64, 0);
        File.WriteAllBytes(midiPath, [.. midi]);

        var win = new MainWindow();
        win.ViewModel.ThemeIndex = 0;
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;
            vm.SidFont.LoadPackFile(sidFontPath, append: false);
            vm.Session.InputPath = midiPath;
            Dispatcher.UIThread.RunJobs();

            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            // 1. Assign a 2-SID Cross-SID tier in TracksView when UseSidFont was off & NumSids == 1
            Assert.Equal(2, vm.Tracks.Tracks.Count);
            vm.Session.UseSidFont = false;
            vm.Session.NumSidsIndex = 0;
            vm.SidFont.SelectTierCard(SidFontTierKinds.CrossSid2v);
            vm.Tracks.PickingForTrack = vm.Tracks.Tracks[1];
            vm.Tracks.AssignSidFontToPickingTrack(vm.SidFont);
            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Session.UseSidFont);
            Assert.True(vm.Session.NumSids >= 2);
            Assert.False(string.IsNullOrWhiteSpace(vm.Tracks.Tracks[1].Override.SidFontEntryId));

            // 2. Customize an instrument in SynthView and verify Play/Render preserves it instead of overwriting
            Assert.True(vm.Synth.Instruments.Count >= 1);
            vm.Synth.Select(vm.Synth.Instruments[0].Id);
            int editedId = vm.Synth.Selected!.Id;
            vm.Synth.InstName = "Custom Violine";
            vm.Synth.CommitName();
            vm.Synth.Attack = 3;
            Dispatcher.UIThread.RunJobs();

            await vm.Preview.RenderAndLoadAsync(0.0, autoPlay: false);
            Dispatcher.UIThread.RunJobs();

            var preserved = Assert.Single(vm.Synth.Instruments, i => i.Id == editedId);
            Assert.Equal("Custom Violine", preserved.Name);
            Assert.Equal(0x30, preserved.Def.Ad & 0xF0);

            // Verify Arrangement dropdown clearly labels 2V-Layer primary vs Sub-Layer and can assign to accompaniment only
            vm.Arrangement.RefreshInstrumentItems();
            Assert.Contains(vm.Arrangement.InstrumentItems, x => x.Contains("2V-Layer", StringComparison.Ordinal));
            Assert.Contains(vm.Arrangement.InstrumentItems, x => x.Contains("Sub-Layer", StringComparison.Ordinal));
            Assert.True(vm.Arrangement.MidiVoices.Count >= 2);
            vm.Arrangement.MidiVoices[1].InstrumentIndex = 1;
            Assert.Equal(editedId, vm.Arrangement.MidiVoices[1].SidInstrumentId);
            Assert.Null(vm.Arrangement.MidiVoices[0].SidInstrumentId);

            // Auditioning a single slot in manual mode must produce audio frames and preserve LastSidInstruments
            int instCountBeforeAudition = vm.Synth.Instruments.Count;
            await vm.Preview.ToggleSlotAuditionAsync(0, vm.Arrangement.MidiVoices[1].Slot);
            Dispatcher.UIThread.RunJobs();
            Assert.True(PreviewAudioService.LastPreviewTimeline.Count > 0);
            Assert.Equal(instCountBeforeAudition, vm.Synth.Instruments.Count);
            vm.Preview.Stop();

            // 3. Create a freehand instrument and then delete it via SynthViewModel
            vm.Synth.CreateFreeInstrument();
            Dispatcher.UIThread.RunJobs();
            int freeId = vm.Synth.Selected!.Id;
            Assert.NotEqual(editedId, freeId);
            Assert.True(vm.Synth.CanDeleteSelected);
            vm.Synth.DeleteSelectedInstrument();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(vm.Synth.Instruments, i => i.Id == freeId);

            // 4. Deleting a single member via DeleteInstrument promotes the next remaining variant;
            //    deleting a selected group header via SynthViewModel deletes the entire group!
            vm.Synth.Select(editedId);
            var v1 = PreviewAudioService.CloneAsVariant(editedId, new InstrumentVariantRule { MinPitch = 60, MaxPitch = 96 });
            var v2 = PreviewAudioService.CloneAsVariant(editedId, new InstrumentVariantRule { MinPitch = 24, MaxPitch = 59 });
            Assert.NotNull(v1);
            Assert.NotNull(v2);
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();

            Assert.True(PreviewAudioService.DeleteInstrument(editedId));
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();

            int expectedHeaderId = v1!.Id;
            var promoted = Assert.Single(vm.Synth.Instruments, i => i.Id == expectedHeaderId);
            Assert.True(promoted.IsGroupHeader);
            Assert.False(promoted.IsGroupChild);
            Assert.Equal(expectedHeaderId, promoted.Rule?.GroupId);
            Assert.Contains(vm.Synth.FilteredInstruments, i => i.Id == expectedHeaderId);
            var child = Assert.Single(vm.Synth.Instruments, i => i.Id == v2!.Id);
            Assert.True(child.IsGroupChild);
            Assert.Equal(expectedHeaderId, child.Rule?.GroupId);

            // Add an outside instrument, then select the group header and delete the entire group
            vm.Synth.CreateFreeInstrument();
            int outsideId = vm.Synth.Selected!.Id;
            vm.Synth.Select(expectedHeaderId);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.CanDeleteSelected);
            vm.Synth.DeleteSelectedInstrument();
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(vm.Synth.Instruments, i => i.Id == expectedHeaderId || i.Id == v1!.Id || i.Id == v2!.Id);
            Assert.Contains(vm.Synth.Instruments, i => i.Id == outsideId);

            // 5. Deleting an instrument used by an active voice blocks autoPlay with a warning instead of resurrecting it
            await vm.Synth.ResetAutoInstrumentsAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.HasInstrumentWarning);

            int usedInstId = vm.Synth.Instruments[0].Id;
            if (vm.Synth.Instruments.Count < 2)
                vm.Synth.CreateFreeInstrument();
            vm.Synth.Select(usedInstId);
            vm.Synth.DeleteSelectedInstrument();
            Dispatcher.UIThread.RunJobs();

            await vm.Preview.RenderAndLoadAsync(0.0, autoPlay: true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.HasInstrumentWarning);
            Assert.DoesNotContain(vm.Synth.Instruments, i => i.Id == usedInstId);

            await vm.Synth.ResetAutoInstrumentsAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.HasInstrumentWarning);
            Assert.Contains(vm.Synth.Instruments, i => i.Id == usedInstId);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string WriteDeterministicMultiTrackMidi(string directory, string fileName)
    {
        string midiPath = Path.Combine(directory, fileName);
        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0, 0, 0, 6, 0, 1, 0, 3, 0x01, 0xE0]); // Format 1, 3 tracks, div 480

        void AddTrack(params byte[] evBytes)
        {
            midi.AddRange("MTrk"u8);
            int len = evBytes.Length + 4;
            midi.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
            midi.AddRange(evBytes);
            midi.AddRange([0x00, 0xFF, 0x2F, 0x00]);
        }

        // Track 0: 120 BPM
        AddTrack(0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20);

        // Track 1 (Lead, ch 0, GM 40 Violin): 36 quarter notes (9 bars)
        var t1 = new List<byte> { 0x00, 0xC0, 40 };
        byte[] leadPitches = [69, 71, 72, 74];
        for (int i = 0; i < 36; i++)
        {
            byte p = leadPitches[i % leadPitches.Length];
            t1.AddRange([0x00, 0x90, p, 100, 0x83, 0x60, 0x80, p, 0]);
        }
        AddTrack([.. t1]);

        // Track 2 (Accompaniment, ch 1, GM 68 Oboe): 36 quarter notes (9 bars)
        var t2 = new List<byte> { 0x00, 0xC1, 68 };
        byte[] accPitches = [64, 65, 67, 69];
        for (int i = 0; i < 36; i++)
        {
            byte p = accPitches[i % accPitches.Length];
            t2.AddRange([0x00, 0x91, p, 96, 0x83, 0x60, 0x81, p, 0]);
        }
        AddTrack([.. t2]);

        File.WriteAllBytes(midiPath, [.. midi]);
        return midiPath;
    }

    [AvaloniaFact]
    public async Task C166_SlotAuditionAndFullPlay_WorkWithoutWarning()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = WriteDeterministicMultiTrackMidi(_tempDir, "c166_slot_audition.mid");
        string sfPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sidfonts", "Default_GM_8580.sidfont");
        Assert.True(File.Exists(sfPath), $"Missing SidFont pack: {sfPath}");

        PreviewAudioService.ClearSidInstruments();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;
            vm.SidFont.LoadPackFile(sfPath, append: false);
            vm.Session.InputPath = midiPath;
            Dispatcher.UIThread.RunJobs();
            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            var sf = SidFontArchive.Load(sfPath);
            var violin = sf.Bank.Entries.First(e => e.Id == "gm:040").Cells.SelectMany(c => c.Tiers).First(t => t.Layers.Count == 1);
            var oboe2v = sf.Bank.Entries.First(e => e.Id == "gm:068").Cells.SelectMany(c => c.Tiers)
                .First(t => t.Layers.Count == 2 && t.Layers.All(l => l.LayerVol >= 8));
            var violinDef = PreviewAudioService.ImportOrReplaceFromSidFontTier(violin, "Violin")!;
            var oboeDef = PreviewAudioService.ImportOrReplaceFromSidFontTier(oboe2v, "Oboe")!;
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();

            // Assign Violin and Oboe in Strophe 1 using the actual returned IDs
            Assert.True(vm.Session.StrophePlan.Count > 0);
            Assert.True(vm.Session.StrophePlan[0].AccompanimentSlots.Count > 0);
            vm.Session.StrophePlan[0].LeadSidInstrumentId = violinDef.Id;
            vm.Session.StrophePlan[0].AccompanimentSlots[0].SidInstrumentId = oboeDef.Id;

            // 1. Audition Spur 2 (AccompanimentSlots[0]) — must play both Oboe primary and SL1 Oboe 2V layer
            var slot = vm.Session.StrophePlan[0].AccompanimentSlots[0];
            await vm.Preview.ToggleSlotAuditionAsync(0, slot);
            Dispatcher.UIThread.RunJobs();
            Assert.True(PreviewAudioService.GetStatus().TotalFrames > 0, "Slot audition produced 0 frames.");

            // 2. Stop slot audition, then click bottom Play button (TogglePlayAsync) -> must render & play full arrangement without warning
            vm.Preview.Stop();
            await vm.Preview.TogglePlayAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Preview.HasInstrumentWarning, $"Unexpected warning: {vm.Preview.InstrumentWarningText}");
            Assert.True(PreviewAudioService.GetStatus().TotalFrames > 0, "Full play produced 0 frames.");
            Assert.True(PreviewAudioService.GetStatus().IsPlaying, "Full play did not start.");
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, n => n.SidInstId == violinDef.Id);
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, n => n.SidInstId == oboeDef.Id);
            var oboeLayerIds = PreviewAudioService.LastSidInstruments
                .Where(i => i.Id == oboeDef.DualLayerInstId || i.BakedFromInstId == oboeDef.DualLayerInstId)
                .Select(i => i.Id)
                .ToHashSet();
            Assert.Contains(PreviewAudioService.LastPreviewTimeline, n => oboeLayerIds.Contains(n.SidInstId));
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task C166_DeletePredefined_ImportViolinAndOboe2V_PrewarmAndPlay_WorksWithoutWarning()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = WriteDeterministicMultiTrackMidi(_tempDir, "c166_delete_import.mid");
        string sfPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sidfonts", "Default_GM_8580.sidfont");
        Assert.True(File.Exists(sfPath), $"Missing SidFont pack: {sfPath}");

        PreviewAudioService.ClearSidInstruments();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;

            // Match user's toolbar: 2x 8580/8580 · PAL · 4x, Accompany = On
            vm.Session.NumSidsIndex = 1; // 2 SIDs
            vm.Session.Multispeed = 4; // 4x
            vm.Session.AccompanyModeIndex = 1; // Ein (On)
            Dispatcher.UIThread.RunJobs();

            // Step 1: Load deterministic multi-track MIDI
            vm.Session.InputPath = midiPath;
            Dispatcher.UIThread.RunJobs();
            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            // Step 2: Delete all predefined instrument groups via Synth UI
            while (vm.Synth.Instruments.Count > 0)
            {
                vm.Synth.Selected = vm.Synth.Instruments[0];
                vm.Synth.DeleteSelectedInstrument();
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Empty(PreviewAudioService.LastSidInstruments);

            // Step 3 & 4: Import Violin 1V Filtered & Oboe 2V Same Chip
            vm.SidFont.LoadPackFile(sfPath, append: false);
            Dispatcher.UIThread.RunJobs();
            var allEntries = vm.SidFont.CategoryGroups.SelectMany(g => g.Entries).ToList();
            vm.SidFont.SelectEntry(allEntries.First(e => e.Entry.GmProgram == 40));
            Dispatcher.UIThread.RunJobs();
            vm.SidFont.SelectTierCard(SidFontTierKinds.Filtered1v);
            vm.Synth.ImportFromSidFont(vm.SidFont, replaceSelected: false, asVariant: false);
            Dispatcher.UIThread.RunJobs();
            int violinId = vm.Synth.Selected!.Id;

            var oboeEntry = allEntries.First(e => e.Entry.GmProgram == 68);
            vm.SidFont.SelectEntry(oboeEntry);
            Dispatcher.UIThread.RunJobs();
            SelectFirstCellWithTier(vm.SidFont, oboeEntry.Entry, SidFontTierKinds.SameChip2v);
            vm.SidFont.SelectTierCard(SidFontTierKinds.SameChip2v);
            vm.Synth.ImportFromSidFont(vm.SidFont, replaceSelected: false, asVariant: false);
            Dispatcher.UIThread.RunJobs();
            var oboeDef = vm.Synth.Selected!.Def;
            int oboeId = oboeDef.Id;
            int oboeSubId = oboeDef.DualLayerInstId;
            Assert.True(oboeSubId > 0, "Expected 2V Oboe to allocate a sub-layer instrument.");

            // Step 5: Assign Violin and Oboe (2V-Layer) in Arrange
            vm.ActiveWorkspace = Workspace.Arrangement;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Arrangement.MidiVoices.Count >= 2);
            vm.Arrangement.MidiVoices[0].InstrumentIndex = 1; // #01 Violin
            vm.Arrangement.MidiVoices[1].InstrumentIndex = 2; // #02 Oboe (2V-Layer)
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(violinId, vm.Arrangement.MidiVoices[0].SidInstrumentId);
            Assert.Equal(oboeId, vm.Arrangement.MidiVoices[1].SidInstrumentId);

            // Simulate the 500ms background prewarm populating _lastPreparedAlloc BEFORE the user clicks Play!
            await vm.Preview.PrewarmSnapshotAsync();
            Dispatcher.UIThread.RunJobs();

            // Step 6a: Slot Audition on Spur 1 (Oboe 2V) — timeline must reflect only the auditioned slot
            await vm.Preview.ToggleSlotAuditionAsync(0, vm.Arrangement.MidiVoices[1].Slot);
            Dispatcher.UIThread.RunJobs();
            Assert.True(PreviewAudioService.GetStatus().TotalFrames > 0);
            Assert.False(vm.Preview.HasInstrumentWarning, $"SlotAudition warning: {vm.Preview.InstrumentWarningText}");
            var slotTl = PreviewAudioService.LastPreviewTimeline;
            Assert.Contains(slotTl, n => n.SidInstId == oboeId);
            Assert.Contains(slotTl, n => n.SidInstId == oboeSubId);
            Assert.DoesNotContain(slotTl, n => n.SidInstId == violinId);

            // Step 6b: Big Play button (with warm _lastPreparedAlloc cache!) — restores full arrangement timeline
            vm.Preview.Stop();
            await vm.Preview.TogglePlayAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Preview.HasInstrumentWarning, $"FullPlay warning: {vm.Preview.InstrumentWarningText}");
            Assert.True(PreviewAudioService.GetStatus().TotalFrames > 0);
            Assert.True(PreviewAudioService.GetStatus().IsPlaying);

            var tl = PreviewAudioService.LastPreviewTimeline;
            var oboeL0Ids = PreviewAudioService.LastSidInstruments
                .Where(i => i.Id == oboeId || i.BakedFromInstId == oboeId)
                .Select(i => i.Id)
                .ToHashSet();
            oboeL0Ids.Add(oboeId);
            var oboeSubIds = PreviewAudioService.LastSidInstruments
                .Where(i => i.Id == oboeSubId || i.BakedFromInstId == oboeSubId)
                .Select(i => i.Id)
                .ToHashSet();
            oboeSubIds.Add(oboeSubId);
            int oboeL0 = tl.Count(n => oboeL0Ids.Contains(n.SidInstId));
            int oboeL1 = tl.Count(n => oboeSubIds.Contains(n.SidInstId));
            Assert.Contains(tl, n => n.SidInstId == violinId);
            Assert.True(oboeL0 >= 30, $"Expected >=30 Oboe L0 (#{oboeId}, incl. baked/dry variants) notes, got {oboeL0}");
            Assert.True(oboeL1 >= 30, $"Expected >=30 Oboe L1 (#{oboeSubId}) notes (including slurs), got {oboeL1}");

            // Step 6c: Deleting Oboe makes slot audition fail validation consistently with full Play
            vm.Preview.Stop();
            PreviewAudioService.DeleteInstrument(oboeId);
            await vm.Preview.ToggleSlotAuditionAsync(0, vm.Arrangement.MidiVoices[1].Slot);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Preview.HasInstrumentWarning);
            Assert.False(PreviewAudioService.GetStatus().IsPlaying);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ProjectArchive_SaveAndLoad_PreservesFrozenInstrumentsBaselinesHardwareAndEmbeddedMidi()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = WriteDeterministicMultiTrackMidi(_tempDir, "archive_roundtrip.mid");
        string sfPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "sidfonts", "Default_GM_8580.sidfont");
        string projPath = Path.Combine(_tempDir, "my_song.chipforge");
        Assert.True(File.Exists(sfPath), $"Missing SidFont pack: {sfPath}");

        PreviewAudioService.ClearSidInstruments();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;

            vm.Session.NumSidsIndex = 1; // 2 SIDs
            vm.Session.Multispeed = 4;   // 4x
            vm.Session.EmbedSourceMidi = true;
            vm.Session.InputPath = midiPath;
            Dispatcher.UIThread.RunJobs();
            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            // Replace palette with Violin 1V + Oboe 2V
            while (vm.Synth.Instruments.Count > 0)
            {
                vm.Synth.Selected = vm.Synth.Instruments[0];
                vm.Synth.DeleteSelectedInstrument();
                Dispatcher.UIThread.RunJobs();
            }

            vm.SidFont.LoadPackFile(sfPath, append: false);
            Dispatcher.UIThread.RunJobs();
            var allEntries = vm.SidFont.CategoryGroups.SelectMany(g => g.Entries).ToList();
            vm.SidFont.SelectEntry(allEntries.First(e => e.Entry.GmProgram == 40));
            Dispatcher.UIThread.RunJobs();
            vm.SidFont.SelectTierCard(SidFontTierKinds.Filtered1v);
            vm.Synth.ImportFromSidFont(vm.SidFont, replaceSelected: false, asVariant: false);
            Dispatcher.UIThread.RunJobs();

            var oboeEntry = allEntries.First(e => e.Entry.GmProgram == 68);
            vm.SidFont.SelectEntry(oboeEntry);
            Dispatcher.UIThread.RunJobs();
            SelectFirstCellWithTier(vm.SidFont, oboeEntry.Entry, SidFontTierKinds.SameChip2v);
            vm.SidFont.SelectTierCard(SidFontTierKinds.SameChip2v);
            vm.Synth.ImportFromSidFont(vm.SidFont, replaceSelected: false, asVariant: false);
            Dispatcher.UIThread.RunJobs();

            var oboeId = vm.Synth.Selected!.Id;
            byte origAd = vm.Synth.Selected.Def.Ad;
            Assert.False(vm.Synth.IsSelectedModifiedFromBaseline);

            // Tweak Oboe Attack knob -> must mark modified vs frozen baseline
            vm.Synth.Attack = Math.Clamp(((origAd >> 4) & 0x0F) == 12 ? 3 : 12, 0, 15);
            Dispatcher.UIThread.RunJobs();
            byte editedAd = vm.Synth.Selected.Def.Ad;
            Assert.NotEqual(origAd, editedAd);
            Assert.True(vm.Synth.IsSelectedModifiedFromBaseline);

            // Assign in Arrange
            vm.ActiveWorkspace = Workspace.Arrangement;
            Dispatcher.UIThread.RunJobs();
            vm.Arrangement.MidiVoices[0].InstrumentIndex = 1;
            vm.Arrangement.MidiVoices[1].InstrumentIndex = 2;
            Dispatcher.UIThread.RunJobs();

            // Save .chipforge archive & delete original external MIDI to prove self-contained embedding
            vm.Session.SaveProject(projPath);
            Assert.True(File.Exists(projPath));
            File.Delete(midiPath);

            // Reset session completely, then load .chipforge
            PreviewAudioService.ClearSidInstruments();
            vm.Session.NumSidsIndex = 0;
            vm.Session.Multispeed = 1;
            vm.Session.LoadProject(projPath);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(2, vm.Session.NumSids);
            Assert.Equal(4, vm.Session.Multispeed);
            Assert.True(vm.Session.HasMidi);
            Assert.Equal(3, PreviewAudioService.LastSidInstruments.Count);

            var restoredOboe = PreviewAudioService.LastSidInstruments.First(i => i.Id == oboeId);
            Assert.Equal(editedAd, restoredOboe.Ad);
            Assert.True(PreviewAudioService.IsInstrumentModifiedFromBaseline(oboeId));

            // Reset to frozen baseline snapshot in Synth -> restores original AD without needing .sidfont!
            // (Synth.Instruments must already be synced automatically by LoadProject without manual RefreshInstruments!)
            Assert.False(vm.Session.IsPlanBusy);
            Assert.Equal(3, vm.Synth.Instruments.Count);
            vm.Synth.Select(oboeId);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.Synth.IsSelectedModifiedFromBaseline);
            vm.Synth.ResetSelectedToBaseline();
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Synth.IsSelectedModifiedFromBaseline);
            Assert.Equal(origAd, PreviewAudioService.LastSidInstruments.First(i => i.Id == oboeId).Ad);
            Assert.True(vm.Session.HasUnsavedChanges);

            // Full Play works immediately on the loaded project
            await vm.Preview.TogglePlayAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Preview.HasInstrumentWarning, $"Loaded project Play warning: {vm.Preview.InstrumentWarningText}");
            Assert.True(PreviewAudioService.GetStatus().IsPlaying);

            // Verify all 4 new project/baseline locale keys across all 10 languages
            string prevLang = Loc.Instance.CurrentLanguage;
            try
            {
                foreach (string lang in new[] { "de", "en", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv" })
                {
                    Loc.Instance.SetLanguage(lang);
                    foreach (string key in new[] { "SynthResetBaseline", "SynthResetBaselineTip", "EmbedSourceMidi", "EmbedSourceMidiTip" })
                    {
                        string val = Loc.Instance[key];
                        Assert.False(string.IsNullOrWhiteSpace(val), $"Missing locale value for {lang}:{key}");
                        Assert.NotEqual(key, val);
                    }
                }
            }
            finally
            {
                Loc.Instance.SetLanguage(prevLang);
            }
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void LocaleKeys_AuditionSoloLayer_ResolvedInEnAndDe()
    {
        string prevLang = Loc.Instance.CurrentLanguage;
        try
        {
            foreach (string lang in new[] { "en", "de" })
            {
                Loc.Instance.SetLanguage(lang);
                string label = Loc.Instance["AuditionSoloLayer"];
                string tip = Loc.Instance["AuditionSoloLayerTip"];
                Assert.False(string.IsNullOrWhiteSpace(label), $"AuditionSoloLayer empty for {lang}");
                Assert.NotEqual("AuditionSoloLayer", label);
                Assert.False(string.IsNullOrWhiteSpace(tip), $"AuditionSoloLayerTip empty for {lang}");
                Assert.NotEqual("AuditionSoloLayerTip", tip);
            }
        }
        finally
        {
            Loc.Instance.SetLanguage(prevLang);
        }
    }

    [AvaloniaFact]
    public async Task DeleteSelectedInstrument_CleansUpOrphanedArrangementAndStrophePlanIds()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = WriteDeterministicMultiTrackMidi(_tempDir, "delete_cleanup.mid");
        string sidFontPath = Path.Combine(_tempDir, "delete_cleanup.sidfont");
        SidFontArchive.Save(sidFontPath, BuildSyntheticPack());

        PreviewAudioService.ClearSidInstruments();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;
            vm.SidFont.LoadPackFile(sidFontPath, append: false);
            vm.Session.InputPath = midiPath;
            Dispatcher.UIThread.RunJobs();
            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            Dispatcher.UIThread.RunJobs();
            int customId = vm.Synth.Selected!.Id;

            Assert.True(vm.Session.StrophePlan.Count > 0);
            Assert.True(vm.Arrangement.MidiVoices.Count >= 2);
            vm.Session.StrophePlan[0].LeadSidInstrumentId = customId;
            vm.Session.StrophePlan[0].AccompanimentSlots[0].SidInstrumentId = customId;
            vm.Arrangement.RefreshInstrumentItems();
            int arrIdx = vm.Arrangement.MidiVoices[1].InstrumentIndex;
            Assert.True(arrIdx > 0, "Expected Arrangement ComboBox index > 0 for assigned custom instrument.");
            Assert.Equal(customId, vm.Session.StrophePlan[0].AccompanimentSlots[0].SidInstrumentId);

            vm.Synth.Select(customId);
            vm.Synth.DeleteSelectedInstrument();
            Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain(vm.Synth.Instruments, i => i.Id == customId);
            Assert.Null(vm.Session.StrophePlan[0].LeadSidInstrumentId);
            Assert.Null(vm.Session.StrophePlan[0].AccompanimentSlots[0].SidInstrumentId);
            Assert.Null(vm.Arrangement.MidiVoices[1].SidInstrumentId);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ProjectArchive_SamePathReload_NonEmbeddedRelativeMidi_AndEmptyReset_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = WriteDeterministicMultiTrackMidi(_tempDir, "rel_song.mid");
        string projRelPath = Path.Combine(_tempDir, "rel_project.chipforge");
        string projEmptyPath = Path.Combine(_tempDir, "empty_project.chipforge");

        PreviewAudioService.ClearSidInstruments();
        var win = new MainWindow();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            var vm = win.ViewModel;

            // 1. Save with EmbedSourceMidi = false and AutoGenerateArrangementOnLoad = true
            vm.Session.AutoGenerateArrangementOnLoad = true;
            vm.Session.EmbedSourceMidi = false;
            vm.Session.InputPath = midiPath;
            Dispatcher.UIThread.RunJobs();
            await vm.Preview.WaitForPrewarmAsync();
            Dispatcher.UIThread.RunJobs();

            vm.Synth.CreateFreeInstrument();
            int customId = vm.Synth.Selected!.Id;
            vm.Session.SaveProject(projRelPath);
            var loadedRaw = ProjectArchive.Load(projRelPath);
            Assert.Null(loadedRaw.EmbeddedSourceBytes);
            Assert.Equal("rel_song.mid", loadedRaw.Manifest.Source.MidiRelativePath);

            // 2. Reload same MIDI project while already open + AutoGenerateArrangementOnLoad = true -> IsPlanBusy must stay false
            vm.Session.LoadProject(projRelPath);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Session.IsPlanBusy);
            Assert.True(vm.Session.HasMidi);
            Assert.Contains(vm.Synth.Instruments, i => i.Id == customId);

            // 3. Load an empty ("none") project -> clears previous InputPath, TrackSummaries, StrophePlan, and instruments
            ProjectArchive.Save(projEmptyPath, new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest { Source = new ProjectSourceSpec { InputKind = "none" } },
            });
            vm.Session.LoadProject(projEmptyPath);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.Session.IsPlanBusy);
            Assert.False(vm.Session.HasMidi);
            Assert.Equal("", vm.Session.InputPath);
            Assert.Empty(vm.Session.TrackSummaries);
            Assert.Empty(vm.Session.StrophePlan);
            Assert.Empty(vm.Synth.Instruments);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ProjectArchive_StandaloneMultiSubtune_ReloadWithSameIds_BaselineResetWithoutSidFont_AndCleanDirtyState()
    {
        PreviewAudioService.Stop();
        PreviewAudioService.ClearSidInstruments();

        var vm = new MainViewModel();
        var win = new MainWindow { DataContext = vm };
        win.Show();
        Dispatcher.UIThread.RunJobs();

        string projPath = Path.Combine(_tempDir, "standalone_multi.chipforge");
        try
        {
            vm.Session.StartNewStandaloneSong(bpm: 120.0, bars: 4, tsNum: 4);
            vm.Session.Subtunes.Add(new SubtuneEntry { Name = "01 Boss", TrackerOverrides = [new TrackerCellOverride { Channel = 0, Row = 1, Data = 0x22 }] });
            PreviewAudioService.EnsureDefaultSidInstrumentsLoaded();
            vm.Synth.RefreshInstruments();
            Dispatcher.UIThread.RunJobs();

            var firstItem = vm.Synth.Instruments.First();
            byte initialAd = firstItem.Def.Ad;
            firstItem.Def.Ad = 0x99;
            PreviewAudioService.MarkInstrumentCustomized(firstItem.Def);
            Dispatcher.UIThread.RunJobs();

            vm.Session.SaveProject(projPath);
            vm.Session.ClearDirty();
            Assert.False(vm.Session.HasUnsavedChanges);

            // Mutate in-place again, then reload same Standalone project (same IDs/Names) -> must revert Ad and keep HasUnsavedChanges == false
            firstItem.Def.Ad = 0xAA;
            PreviewAudioService.MarkInstrumentCustomized(firstItem.Def);
            Dispatcher.UIThread.RunJobs();

            vm.Session.ClearDirty();
            vm.Session.LoadProject(projPath);
            Dispatcher.UIThread.RunJobs();

            Assert.False(vm.Session.HasUnsavedChanges);
            Assert.True(vm.Session.IsStandaloneMode);
            Assert.Equal(2, vm.Session.Subtunes.Count);
            var reloadedItem = vm.Synth.Instruments.First(i => i.Id == firstItem.Id);
            Assert.Equal((byte)0x99, reloadedItem.Def.Ad);

            // Reset to baseline must still work even after clearing all loaded .sidfont packs
            vm.SidFont.ClearPacks();
            vm.Session.ActiveSidFontStack = null;
            vm.Session.ActiveSidFontPaths = null;
            Assert.True(PreviewAudioService.ResetInstrumentToBaseline(firstItem.Id));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(initialAd, vm.Synth.Instruments.First(i => i.Id == firstItem.Id).Def.Ad);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.SidFont.StopAudition();
            win.ViewModel.Session.ClearDirty();
            Dispatcher.UIThread.RunJobs();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void SelectFirstCellWithTier(SidFontViewModel sf, SidFontEntry entry, string tierKind)
    {
        var cell = entry.Cells.First(c => c.Tiers.Any(t => string.Equals(t.Kind, tierKind, StringComparison.OrdinalIgnoreCase)));
        int ri = Array.IndexOf(sf.RegisterOptions, cell.Register);
        int vi = Array.IndexOf(sf.VelocityOptions, cell.VelocityBand);
        int di = Array.IndexOf(sf.DurationOptions, cell.Duration);
        int ai = Array.IndexOf(sf.ArticulationOptions, cell.Articulation);
        sf.SelectSamplerQuad(ri, vi, di, ai, audition: false);
    }
}
