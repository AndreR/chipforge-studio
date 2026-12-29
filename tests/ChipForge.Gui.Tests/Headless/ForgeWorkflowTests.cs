using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Services;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class ForgeWorkflowTests : IDisposable
{
    private readonly string _tempDir;

    public ForgeWorkflowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_ForgeTests_{Guid.NewGuid():N}");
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

    private static SidFontTier BuildTestTier() => new()
    {
        Kind = SidFontTierKinds.Dry1v,
        Voices = 1,
        Chips = ["8580"],
        NeedsFilter = false,
        Loss = 0.35f,
        TableCost = new SidFontTableCost { WtRows = 1 },
        Layers =
        [
            new SidFontLayer
            {
                Chip = "8580",
                LayerVol = 15,
                Genome = new SidFontGenomeData
                {
                    Ad = 0x09,
                    Sr = 0xA8,
                    PtInit = 0x0800,
                    WtRows = [new SidFontWtRow(0x41, 0x00)],
                },
            },
        ],
    };

    private static SidFontFile BuildTestPack(int multispeed = 1)
    {
        var tier = BuildTestTier();
        var melodicEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            Category = "melodic",
            GmProgram = 0,
            Cells =
            [
                new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [tier] },
                new SidFontCell { Register = "high", Duration = "short", VelocityBand = "hard", Articulation = "retrigger", Tiers = [tier] },
            ],
        };
        var drumEntry = new SidFontEntry
        {
            Id = "perc:36",
            Name = "Bass Drum 1",
            Category = "percussion",
            GmPercNote = 36,
            Cells =
            [
                new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [tier] },
            ],
        };
        var comboEntry = new SidFontEntry
        {
            Id = "combo:000+048",
            Name = "Piano + Strings",
            Category = "combo",
            ComboLayers = [new SidFontComboLayer { Program = 0 }, new SidFontComboLayer { Program = 48 }],
            Cells =
            [
                new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [tier] },
            ],
        };
        string profile = SidFontManifest.BuildProfileKey("8580", multispeed);
        return new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = SidFontArchive.FormatVersion,
                Id = $"test_pack_{multispeed}x",
                Name = $"Test Pack {multispeed}x",
                PrimaryChip = "8580",
                Multispeed = multispeed,
                DefaultProfile = profile,
                Profiles = [profile],
                SupportedChipProfiles = [["8580"]],
            },
            Bank = new SidFontBank { Entries = [melodicEntry, drumEntry, comboEntry] },
            ActiveProfile = profile,
        };
    }

    [AvaloniaFact]
    public void OpenForEntryAndCombo_SetsFiltersPendingComboAndClearsCleanly()
    {
        using var _ = new SettingsBackupScope();
        string packPath = Path.Combine(_tempDir, "forge_entry_test.sidfont");
        var pack = BuildTestPack(1);
        SidFontArchive.Save(packPath, pack);

        var mainVm = new MainViewModel();
        try
        {
            mainVm.SidFont.LoadPackFile(packPath, append: false);
            var forge = mainVm.Forge;
            int openRequests = 0;
            forge.OpenWindowRequested += () => openRequests++;

            // 1. Melodic entry
            forge.OpenForEntry(packPath, pack.Bank.Entries[0]);
            Assert.True(forge.IsImproveMode);
            Assert.True(forge.IncludeMelodic);
            Assert.False(forge.IncludeDrums);
            Assert.False(forge.IncludeCombos);
            Assert.Equal("0", forge.ProgramFilterText);
            Assert.False(forge.HasPendingCombo);
            Assert.Equal(1, openRequests);

            // 2. Drum entry
            forge.OpenForEntry(packPath, pack.Bank.Entries[1]);
            Assert.True(forge.IsImproveMode);
            Assert.False(forge.IncludeMelodic);
            Assert.True(forge.IncludeDrums);
            Assert.False(forge.IncludeCombos);
            Assert.Equal("36", forge.ProgramFilterText);
            Assert.False(forge.HasPendingCombo);

            // 3. Combo entry with ComboLayers delegates to OpenForCombo
            forge.OpenForEntry(packPath, pack.Bank.Entries[2]);
            Assert.True(forge.IsImproveMode);
            Assert.True(forge.HasPendingCombo);
            Assert.NotNull(forge.PendingComboSpec);
            Assert.Equal("combo:000+048", forge.PendingComboSpec!.Id);
            Assert.False(string.IsNullOrWhiteSpace(forge.PendingComboBannerText));
            Assert.False(forge.IncludeMelodic);
            Assert.False(forge.IncludeDrums);
            Assert.False(forge.IncludeCombos);

            forge.ClearPendingCombo();
            Assert.False(forge.HasPendingCombo);
            Assert.Null(forge.PendingComboSpec);

            // 4. OpenForCombo with improve = false enters Build mode
            var customCombo = new SidFontComboSpec
            {
                Id = "combo:001+049",
                Name = "Bright + SlowStrings",
                Layers = [new SidFontComboLayer { Program = 1 }, new SidFontComboLayer { Program = 49 }],
            };
            forge.OpenForCombo(packPath, customCombo, improve: false);
            Assert.True(forge.IsBuildMode);
            Assert.True(forge.HasPendingCombo);
            Assert.Equal(Loc.Format("ForgeComboReadySummary", customCombo.Name, 2), forge.SummaryText);

            // 5. Generic fallback entry (no GmProgram, no GmPercNote, no ComboLayers, non-combo id)
            forge.OpenForEntry(packPath, new SidFontEntry { Id = "custom:lead", Name = "Custom Lead", Category = "melodic" });
            Assert.True(forge.IncludeMelodic);
            Assert.True(forge.IncludeCombos);
            Assert.True(forge.IncludeDrums);
            Assert.Equal("", forge.ProgramFilterText);

            // 6. Combo ID entry without ComboLayers
            forge.OpenForEntry(packPath, new SidFontEntry { Id = "combo:legacy", Name = "Legacy Combo", Category = "combo" });
            Assert.False(forge.IncludeMelodic);
            Assert.True(forge.IncludeCombos);
            Assert.False(forge.IncludeDrums);
            Assert.Equal("combo:legacy", forge.ProgramFilterText);
        }
        finally
        {
            mainVm.Session.ClearDirty();
            mainVm.Shutdown();
        }
    }

    [AvaloniaFact]
    public void ForgeWindow_LifecycleTileClickFilterPreviewAndTelemetry_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string packPath = Path.Combine(_tempDir, "forge_window_test.sidfont");
        SidFontArchive.Save(packPath, BuildTestPack(1));

        var mainVm = new MainViewModel();
        ForgeWindow? win = null;
        try
        {
            mainVm.SidFont.LoadPackFile(packPath, append: false);
            var forge = mainVm.Forge;
            forge.ShowFullBankCommand.Execute(null);
            forge.ProgramFilterText = "0";
            forge.IncludeMelodic = true;
            forge.IncludeDrums = false;
            forge.IncludeCombos = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(string.IsNullOrWhiteSpace(forge.FilterMatchSummary));

            forge.PendingComboSpec = new SidFontComboSpec
            {
                Id = "combo:000+048",
                Name = "Test Combo",
                Layers = [new SidFontComboLayer { Program = 0 }, new SidFontComboLayer { Program = 48 }],
            };

            win = new ForgeWindow(forge);
            win.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.NotEmpty(forge.ClusterTiles);

            string? inspectedEntry = null;
            string? inspectedCell = null;
            forge.InspectTileRequested += (_, _, entryId, cellKey) =>
            {
                inspectedEntry = entryId;
                inspectedCell = cellKey;
            };

            var doneTile = forge.ClusterTiles.First(t => t.State == ForgeTileVisualState.Done);
            var clusterMap = win.FindControl<ForgeClusterMapControl>("ClusterMap");
            Assert.NotNull(clusterMap);
            forge.NotifyTileClicked(doneTile);
            Assert.Equal(doneTile.EntryId, inspectedEntry);
            Assert.Equal(doneTile.CellKey, inspectedCell);

            // Clear pending combo via ForgeWindow handler
            var clearMethod = typeof(ForgeWindow).GetMethod("OnClearPendingComboClick", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(clearMethod);
            clearMethod!.Invoke(win, [null, new Avalonia.Interactivity.RoutedEventArgs()]);
            Assert.False(forge.HasPendingCombo);

            // OnTelemetrySampled clears queue when not running
            forge.SelectedWorkerChoice = "Auto";
            forge.OnTelemetrySampled(new HardwareTelemetrySample(25.0, false, "", 0, 0, 0, 0, 0));
            forge.TogglePause(); // safe no-op when idle
            forge.Cancel();      // safe no-op when idle

            win.Close();
            Dispatcher.UIThread.RunJobs();
            win = null;
        }
        finally
        {
            win?.Close();
            Dispatcher.UIThread.RunJobs();
            mainVm.Session.ClearDirty();
            mainVm.Shutdown();
        }
    }

    [AvaloniaFact]
    public async Task StartSyncAndBackport_EnforceValidationAndErrorGuards()
    {
        using var _ = new SettingsBackupScope();
        string base1xPath = Path.Combine(_tempDir, "base_1x.sidfont");
        string target1xPath = Path.Combine(_tempDir, "target_1x.sidfont");
        string higher4xPath = Path.Combine(_tempDir, "source_4x.sidfont");
        string dummySf2 = Path.Combine(_tempDir, "dummy.sf2");

        SidFontArchive.Save(base1xPath, BuildTestPack(1));
        SidFontArchive.Save(target1xPath, BuildTestPack(1));
        SidFontArchive.Save(higher4xPath, BuildTestPack(4));
        File.WriteAllText(dummySf2, "RIFF");

        var mainVm = new MainViewModel();
        try
        {
            var forge = mainVm.Forge;

            // 1. StartAsync without SF2 sets error summary cleanly
            forge.Sf2Path = Path.Combine(_tempDir, "missing.sf2");
            await forge.StartAsync();
            Assert.Equal(Loc.Instance["ForgeErrSelectSf2"], forge.SummaryText);
            Assert.False(forge.IsRunning);

            // 2. SyncFromBaseAsync with existing target archive at <= base multispeed returns ForgeSyncMultispeedError
            forge.OutputPath = target1xPath;
            forge.MultispeedIndex = 0; // 1x
            await forge.SyncFromBaseAsync(base1xPath);
            Assert.False(forge.IsRunning);
            Assert.Equal(
                Loc.Format("ForgeErrorPrefix", Loc.Format("ForgeSyncMultispeedError", 1, 1)),
                forge.SummaryText);

            // 3. BackportFromHigherAsync without SF2 returns ForgeBackportNeedsSf2
            forge.Sf2Path = "";
            await forge.BackportFromHigherAsync(higher4xPath);
            Assert.False(forge.IsRunning);
            Assert.Equal(Loc.Instance["ForgeBackportNeedsSf2"], forge.SummaryText);

            // 4. BackportFromHigherAsync with sourceMs <= targetMs returns ForgeBackportMultispeedError
            forge.Sf2Path = dummySf2;
            forge.OutputPath = target1xPath; // 1x existing target
            await forge.BackportFromHigherAsync(base1xPath); // 1x source -> 1 <= 1 error
            Assert.False(forge.IsRunning);
            Assert.Equal(
                Loc.Format("ForgeErrorPrefix", Loc.Format("ForgeBackportMultispeedError", 1, 1)),
                forge.SummaryText);

            // 5. Missing source path no-ops cleanly
            string prevSummary = forge.SummaryText;
            await forge.SyncFromBaseAsync(Path.Combine(_tempDir, "no_such.sidfont"));
            await forge.BackportFromHigherAsync(Path.Combine(_tempDir, "no_such.sidfont"));
            Assert.Equal(prevSummary, forge.SummaryText);
        }
        finally
        {
            mainVm.Session.ClearDirty();
            mainVm.Shutdown();
        }
    }
}
