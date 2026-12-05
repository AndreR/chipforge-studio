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
            Assert.StartsWith("↪", qLegatoAlias.MainText, StringComparison.Ordinal);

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
            Assert.Contains("↪", sf.ActiveCellSummary);

            // Switch SelectedEntry to Drum entry (Loss 1.10f -> Green for drums, would be Red for melodic)
            sf.SelectEntry(drumItem);
            Dispatcher.UIThread.RunJobs();

            Assert.True(drumItem.IsSelected);
            Assert.False(pianoItem.IsSelected);

            var drumExactQuad = FindQuad("mid", "mid", "short", "retrigger");
            Assert.True(drumExactQuad.IsExact);
            var drumDryCard = Assert.Single(sf.SingleSid1vCards, c => c.Kind == SidFontTierKinds.Dry1v);
            Assert.True(drumDryCard.IsStored);
            Assert.Equal(Color.Parse("#84CC16"), ExtractBrushColor(drumDryCard.AccentBrush));
            Assert.Equal(Color.Parse("#84CC16"), ExtractBrushColor(drumExactQuad.AccentBrush));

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

            Assert.NotNull(win.CaptureRenderedFrame());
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
            win.Close();
        }
    }
}
