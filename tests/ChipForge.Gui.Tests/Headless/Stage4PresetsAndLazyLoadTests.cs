using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using ChipForge.Core.SidFont;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class Stage4PresetsAndLazyLoadTests
{
    private const string DefaultPackEnvVar = "CHIPFORGE_DEFAULT_SIDFONT";

    [AvaloniaFact]
    public void Presets_SetHiFi4xForMusicPresets_And1xForRomBudget()
    {
        var session = new ProjectSession();
        try
        {
            Assert.Equal(4, session.Multispeed);

            session.ApplyPreset(ProjectSession.PresetRomBudget);
            Assert.Equal(1, session.Multispeed);
            Assert.Equal(1, session.NumSids);
            Assert.Equal("5120", session.MaxRamBytesText);
            Assert.True(session.NoMasterVol);

            session.ApplyPreset(ProjectSession.PresetStandard);
            Assert.Equal(4, session.Multispeed);
            Assert.Equal(1, session.NumSids);

            session.ApplyPreset(ProjectSession.PresetMulti2);
            Assert.Equal(4, session.Multispeed);
            Assert.Equal(2, session.NumSids);

            session.ApplyPreset(ProjectSession.PresetMulti3);
            Assert.Equal(4, session.Multispeed);
            Assert.Equal(3, session.NumSids);
        }
        finally
        {
            session.Shutdown();
        }
    }

    [AvaloniaFact]
    public void SettingsPrecedence_SavedSettingsOverrideDefault4xMultispeed()
    {
        var session = new ProjectSession();
        try
        {
            Assert.Equal(4, session.Multispeed);

            SettingsStore.ApplyTo(new GuiToolSettings { Multispeed = 1 }, session);
            Assert.Equal(1, session.Multispeed);

            SettingsStore.ApplyTo(new GuiToolSettings { Multispeed = 2 }, session);
            Assert.Equal(2, session.Multispeed);
        }
        finally
        {
            session.Shutdown();
        }
    }

    [AvaloniaFact]
    public void HardwareRasterWarning_SignalsSevereFor3Sid4x_NoteFor2Sid4x_AndUpdatesOnLanguageChanged()
    {
        string prevLang = Loc.Instance.CurrentLanguage;
        var session = new ProjectSession();
        try
        {
            Loc.Instance.SetLanguage("en");

            session.NumSidsIndex = 0;
            session.Multispeed = 4;
            Assert.False(session.HasHardwareRasterWarning);
            Assert.False(session.IsHardwareRasterWarningSevere);
            Assert.Equal(string.Empty, session.HardwareRasterWarningText);

            session.NumSidsIndex = 1;
            session.Multispeed = 4;
            Assert.True(session.HasHardwareRasterWarning);
            Assert.False(session.IsHardwareRasterWarningSevere);
            Assert.Equal(Loc.Instance["HardwareRasterNote2Sid4x"], session.HardwareRasterWarningText);

            session.NumSidsIndex = 2;
            session.Multispeed = 4;
            Assert.True(session.HasHardwareRasterWarning);
            Assert.True(session.IsHardwareRasterWarningSevere);
            string enWarning = session.HardwareRasterWarningText;
            Assert.Equal(Loc.Instance["HardwareRasterWarn3Sid4x"], enWarning);

            session.NumSidsIndex = 2;
            session.Multispeed = 1;
            Assert.False(session.HasHardwareRasterWarning);
            Assert.False(session.IsHardwareRasterWarningSevere);

            session.NumSidsIndex = 2;
            session.Multispeed = 4;

            var changedProps = new List<string?>();
            void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e) =>
                changedProps.Add(e.PropertyName);

            session.PropertyChanged += OnSessionPropertyChanged;
            try
            {
                Loc.Instance.SetLanguage("de");
                string deWarning = session.HardwareRasterWarningText;
                Assert.Equal(Loc.Instance["HardwareRasterWarn3Sid4x"], deWarning);
                Assert.NotEqual(enWarning, deWarning);
                Assert.Contains(nameof(ProjectSession.HardwareRasterWarningText), changedProps);

                changedProps.Clear();
                Loc.Instance.SetLanguage("en");
                Assert.Equal(enWarning, session.HardwareRasterWarningText);
                Assert.Contains(nameof(ProjectSession.HardwareRasterWarningText), changedProps);
            }
            finally
            {
                session.PropertyChanged -= OnSessionPropertyChanged;
            }
        }
        finally
        {
            Loc.Instance.SetLanguage(prevLang);
            session.Shutdown();
        }
    }

    [Fact]
    public void DefaultPackResolver_Recognizes1x2x4xAndResolvesMatchingSpeed()
    {
        Assert.True(SidFontViewModel.IsDefaultManagedPackFileName("Default_GM_8580_1x.sidfont"));
        Assert.True(SidFontViewModel.IsDefaultManagedPackFileName("Default_GM_8580_2x.sidfont"));
        Assert.True(SidFontViewModel.IsDefaultManagedPackFileName("Default_GM_8580_4x.sidfont"));
        Assert.False(SidFontViewModel.IsDefaultManagedPackFileName("CustomPack.sidfont"));
        Assert.False(SidFontViewModel.IsDefaultManagedPackFileName(null));

        Assert.Equal("Default_GM_8580_1x.sidfont", SidFontViewModel.GetPreferredDefaultPackFileName(1));
        Assert.Equal("Default_GM_8580_2x.sidfont", SidFontViewModel.GetPreferredDefaultPackFileName(2));
        Assert.Equal("Default_GM_8580_4x.sidfont", SidFontViewModel.GetPreferredDefaultPackFileName(4));

        string tempDir = CreateTempDir();
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        try
        {
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, null);

            string dummy1x = Path.Combine(tempDir, "Default_GM_8580_1x.sidfont");
            string dummy2x = Path.Combine(tempDir, "Default_GM_8580_2x.sidfont");
            string dummy4x = Path.Combine(tempDir, "Default_GM_8580_4x.sidfont");
            File.WriteAllBytes(dummy1x, []);
            File.WriteAllBytes(dummy2x, []);
            File.WriteAllBytes(dummy4x, []);

            Assert.Equal(Path.GetFullPath(dummy4x), Path.GetFullPath(SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, dummy1x)!));
            Assert.Equal(Path.GetFullPath(dummy2x), Path.GetFullPath(SidFontViewModel.ResolveDefaultPackPathForMultispeed(2, dummy4x)!));
            Assert.Equal(Path.GetFullPath(dummy1x), Path.GetFullPath(SidFontViewModel.ResolveDefaultPackPathForMultispeed(1, dummy4x)!));
        }
        finally
        {
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
            DeleteTempDir(tempDir);
        }
    }

    [AvaloniaFact]
    public void SyncDefaultPackForMultispeed_Swaps1x2x4xOnSingleDefaultPack_AndPreservesMultiPackStack()
    {
        string tempDir = CreateTempDir();
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        var session = new ProjectSession();
        var vm = new SidFontViewModel(session);
        try
        {
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, null);

            string path1x = Path.Combine(tempDir, "Default_GM_8580_1x.sidfont");
            string path2x = Path.Combine(tempDir, "Default_GM_8580_2x.sidfont");
            string path4x = Path.Combine(tempDir, "Default_GM_8580_4x.sidfont");
            string overlayPath = Path.Combine(tempDir, "CustomOverlay.sidfont");

            SidFontArchive.Save(path1x, BuildMinimalPack("default_1x", "Default 1x", 1));
            SidFontArchive.Save(path2x, BuildMinimalPack("default_2x", "Default 2x", 2));
            SidFontArchive.Save(path4x, BuildMinimalPack("default_4x", "Default 4x", 4));
            SidFontArchive.Save(overlayPath, BuildMinimalPack("custom_overlay", "Custom Overlay", 1));

            vm.LoadPackFile(path1x, append: false);
            Assert.Single(vm.LoadedPacks);
            Assert.EndsWith("Default_GM_8580_1x.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);

            vm.SyncDefaultPackForMultispeed(4);
            Assert.Single(vm.LoadedPacks);
            Assert.EndsWith("Default_GM_8580_4x.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);

            vm.SyncDefaultPackForMultispeed(2);
            Assert.Single(vm.LoadedPacks);
            Assert.EndsWith("Default_GM_8580_2x.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);

            vm.SyncDefaultPackForMultispeed(1);
            Assert.Single(vm.LoadedPacks);
            Assert.EndsWith("Default_GM_8580_1x.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);

            vm.LoadPackFile(overlayPath, append: true);
            Assert.Equal(2, vm.LoadedPacks.Count);

            vm.SyncDefaultPackForMultispeed(4);
            Assert.Equal(2, vm.LoadedPacks.Count);
            Assert.EndsWith("Default_GM_8580_1x.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("CustomOverlay.sidfont", vm.LoadedPacks[1].Path, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            vm.Dispose();
            session.Shutdown();
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
            DeleteTempDir(tempDir);
        }
    }

    [Fact]
    public void DefaultPackResolver_HonorsEnvOverrideEvenWhenBundledPacksExist()
    {
        string tempDir = CreateTempDir();
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        try
        {
            string customPack = Path.Combine(tempDir, "CustomOverride.sidfont");
            string pinned1x = Path.Combine(tempDir, "Default_GM_8580_1x.sidfont");
            string sibling4x = Path.Combine(tempDir, "Default_GM_8580_4x.sidfont");
            File.WriteAllBytes(customPack, []);
            File.WriteAllBytes(pinned1x, []);
            File.WriteAllBytes(sibling4x, []);

            // Custom pack via CHIPFORGE_DEFAULT_SIDFONT must win even though bundled Default_GM_8580_4x.sidfont exists.
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, customPack);
            string? resolvedCustom = SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, sibling4x, honorEnvOverride: true);
            Assert.NotNull(resolvedCustom);
            Assert.Equal(Path.GetFullPath(customPack), Path.GetFullPath(resolvedCustom));

            // Explicitly pinned 1x pack via CHIPFORGE_DEFAULT_SIDFONT must win at Multispeed=4 when honorEnvOverride=true.
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, pinned1x);
            string? resolvedPinned1x = SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, sibling4x, honorEnvOverride: true);
            Assert.NotNull(resolvedPinned1x);
            Assert.Equal(Path.GetFullPath(pinned1x), Path.GetFullPath(resolvedPinned1x));

            // Explicit UI speed switches (honorEnvOverride=false) must ignore the env override and resolve the target speed.
            string? resolved4xOnSwitch = SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, pinned1x, honorEnvOverride: false);
            Assert.NotNull(resolved4xOnSwitch);
            Assert.Equal(Path.GetFullPath(sibling4x), Path.GetFullPath(resolved4xOnSwitch));
        }
        finally
        {
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
            DeleteTempDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task AutoLoadKnownSidFontsCoreAsync_AbortsStaleBackgroundLoadWhenUserLoadsPackMidFlight()
    {
        string tempDir = CreateTempDir();
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        var session = new ProjectSession();
        var vm = new SidFontViewModel(session);
        using var loaderStarted = new ManualResetEventSlim(false);
        using var releaseLoader = new ManualResetEventSlim(false);
        try
        {
            string bgPackPath = Path.Combine(tempDir, "Default_GM_8580_4x.sidfont");
            string overlayPath = Path.Combine(tempDir, "CustomOverlay.sidfont");
            var bgPack = BuildMinimalPack("bg_default_4x", "BG Default 4x", 4);
            SidFontArchive.Save(bgPackPath, bgPack);
            SidFontArchive.Save(overlayPath, BuildMinimalPack("custom_overlay", "Custom Overlay", 4));

            Environment.SetEnvironmentVariable(DefaultPackEnvVar, bgPackPath);
            Assert.False(vm.HasPacks);

            int loaderCalls = 0;
            Task autoLoadTask = vm.AutoLoadKnownSidFontsCoreAsync(path =>
            {
                Interlocked.Increment(ref loaderCalls);
                loaderStarted.Set();
                releaseLoader.Wait(TimeSpan.FromSeconds(10));
                return bgPack;
            });

            Assert.True(loaderStarted.Wait(TimeSpan.FromSeconds(10)), "Background loader did not enter Task.Run.");

            // User loads a custom pack on the UI thread while background AutoLoad is mid-flight.
            vm.LoadPackFile(overlayPath, append: false);
            Assert.True(vm.HasPacks);
            Assert.Single(vm.LoadedPacks);

            releaseLoader.Set();
            await autoLoadTask;

            Assert.Equal(1, Volatile.Read(ref loaderCalls));
            Assert.Single(vm.LoadedPacks);
            Assert.Equal(Path.GetFullPath(overlayPath), Path.GetFullPath(vm.LoadedPacks[0].Path));
        }
        finally
        {
            releaseLoader.Set();
            vm.Dispose();
            session.Shutdown();
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
            DeleteTempDir(tempDir);
        }
    }

    [AvaloniaFact]
    public async Task AutoLoadKnownSidFontsCoreAsync_ReloadsUpdatedPackWhenMultispeedChangesMidFlight()
    {
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        var session = new ProjectSession { Multispeed = 1 };
        var vm = new SidFontViewModel(session);
        using var firstLoadStarted = new ManualResetEventSlim(false);
        using var releaseFirstLoad = new ManualResetEventSlim(false);
        try
        {
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, null);
            Assert.False(vm.HasPacks);

            var loadedPaths = new List<string>();
            Task autoLoadTask = vm.AutoLoadKnownSidFontsCoreAsync(path =>
            {
                int callNum;
                lock (loadedPaths)
                {
                    loadedPaths.Add(path);
                    callNum = loadedPaths.Count;
                }

                if (callNum == 1)
                {
                    firstLoadStarted.Set();
                    releaseFirstLoad.Wait(TimeSpan.FromSeconds(10));
                    return BuildMinimalPack("default_1x", "Default 1x", 1);
                }

                return BuildMinimalPack("default_4x", "Default 4x", 4);
            });

            Assert.True(firstLoadStarted.Wait(TimeSpan.FromSeconds(10)), "First background load did not start.");

            // Multispeed changes from 1x to 4x while the 1x background load is still running.
            session.Multispeed = 4;
            releaseFirstLoad.Set();
            await autoLoadTask;

            Assert.Equal(2, loadedPaths.Count);
            Assert.EndsWith("Default_GM_8580_1x.sidfont", loadedPaths[0], StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("Default_GM_8580_4x.sidfont", loadedPaths[1], StringComparison.OrdinalIgnoreCase);
            Assert.Single(vm.LoadedPacks);
            Assert.EndsWith("Default_GM_8580_4x.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            releaseFirstLoad.Set();
            vm.Dispose();
            session.Shutdown();
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
        }
    }

    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"ChipForge_Stage4Tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for temporary test directory.
        }
    }

    private static SidFontFile BuildMinimalPack(string id, string name, int multispeed) => new()
    {
        Manifest = new SidFontManifest
        {
            FormatVersion = 1,
            Id = id,
            Name = name,
            Version = "1.0.0",
            Multispeed = multispeed,
            PrimaryChip = "8580",
        },
        Bank = new SidFontBank
        {
            Entries =
            [
                new SidFontEntry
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
                            Tiers =
                            [
                                new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Dry1v,
                                    Voices = 1,
                                    Chips = ["8580"],
                                    Loss = 0.25f,
                                    TableCost = new SidFontTableCost { WtRows = 1 },
                                    Layers =
                                    [
                                        new SidFontLayer
                                        {
                                            Chip = "8580",
                                            LayerVol = 15,
                                            Genome = new SidFontGenomeData
                                            {
                                                Ad = 0x19,
                                                Sr = 0xA4,
                                                FirstWave = 0x41,
                                                WtRows = [new SidFontWtRow(0x41, 0x00)],
                                            },
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            ],
        },
    };
}
