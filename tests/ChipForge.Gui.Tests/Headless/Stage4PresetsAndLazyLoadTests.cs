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
    public void SettingsStore_ApplyTo_NormalizesSid2AddressFormats()
    {
        var session = new ProjectSession();
        try
        {
            SettingsStore.ApplyTo(new GuiToolSettings { Sid2Address = "0xD420" }, session);
            Assert.Equal("$D420", session.Sid2Address);

            SettingsStore.ApplyTo(new GuiToolSettings { Sid2Address = "0xD460" }, session);
            Assert.Equal("$D460", session.Sid2Address);

            SettingsStore.ApplyTo(new GuiToolSettings { Sid2Address = "d440" }, session);
            Assert.Equal("$D440", session.Sid2Address);

            SettingsStore.ApplyTo(new GuiToolSettings { Sid2Address = "   " }, session);
            Assert.Equal("$D420", session.Sid2Address);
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
    public void DefaultPackResolver_RecognizesUnifiedMultiProfileDefaultPack()
    {
        Assert.True(SidFontViewModel.IsDefaultManagedPackFileName("Default_GM_8580.sidfont"));
        Assert.False(SidFontViewModel.IsDefaultManagedPackFileName("Default_GM_8580_1x.sidfont"));
        Assert.False(SidFontViewModel.IsDefaultManagedPackFileName("CustomPack.sidfont"));
        Assert.False(SidFontViewModel.IsDefaultManagedPackFileName(null));

        Assert.Equal("Default_GM_8580.sidfont", SidFontViewModel.GetPreferredDefaultPackFileName());

        string tempDir = CreateTempDir();
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        try
        {
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, null);

            string dummyUnified = Path.Combine(tempDir, "Default_GM_8580.sidfont");
            File.WriteAllBytes(dummyUnified, []);

            Assert.Equal(Path.GetFullPath(dummyUnified), Path.GetFullPath(SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, dummyUnified)!));
            Assert.Equal(Path.GetFullPath(dummyUnified), Path.GetFullPath(SidFontViewModel.ResolveDefaultPackPathForMultispeed(2, dummyUnified)!));
            Assert.Equal(Path.GetFullPath(dummyUnified), Path.GetFullPath(SidFontViewModel.ResolveDefaultPackPathForMultispeed(1, dummyUnified)!));
        }
        finally
        {
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
            DeleteTempDir(tempDir);
        }
    }

    [AvaloniaFact]
    public void SyncDefaultPackForMultispeed_SwitchesProfileInMemoryOnMultiProfilePack_AndPreservesMultiPackStack()
    {
        string tempDir = CreateTempDir();
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        var session = new ProjectSession { Multispeed = 1 };
        var vm = new SidFontViewModel(session);
        try
        {
            if (prevEnv is not null)
                Environment.SetEnvironmentVariable(DefaultPackEnvVar, null);

            string unifiedPath = Path.Combine(tempDir, "Default_GM_8580.sidfont");
            string overlayPath = Path.Combine(tempDir, "CustomOverlay.sidfont");

            var p1x = BuildMinimalPack("default_gm", "Default GM", 1);
            var p2x = BuildMinimalPack("default_gm", "Default GM", 2);
            var p4x = BuildMinimalPack("default_gm", "Default GM", 4);
            var multiPack = new SidFontFile
            {
                Manifest = p1x.Manifest with
                {
                    DefaultProfile = "8580_1x",
                    Profiles = ["8580_1x", "8580_2x", "8580_4x"],
                },
                Bank = p1x.Bank,
                ActiveProfile = "8580_1x",
                ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
                {
                    ["8580_1x"] = p1x.Bank,
                    ["8580_2x"] = p2x.Bank,
                    ["8580_4x"] = p4x.Bank,
                },
            };
            SidFontArchive.Save(unifiedPath, multiPack);
            SidFontArchive.Save(overlayPath, BuildMinimalPack("custom_overlay", "Custom Overlay", 1));

            vm.LoadPackFile(unifiedPath, append: false);
            Assert.Single(vm.LoadedPacks);
            Assert.Equal("8580_1x", vm.ActiveStack.Packs[0].ResolveActiveProfile());

            vm.SyncDefaultPackForMultispeed(4);
            Assert.Single(vm.LoadedPacks);
            Assert.Equal("8580_4x", vm.ActiveStack.Packs[0].ResolveActiveProfile());

            vm.SyncDefaultPackForMultispeed(2);
            Assert.Single(vm.LoadedPacks);
            Assert.Equal("8580_2x", vm.ActiveStack.Packs[0].ResolveActiveProfile());

            vm.SyncDefaultPackForMultispeed(1);
            Assert.Single(vm.LoadedPacks);
            Assert.Equal("8580_1x", vm.ActiveStack.Packs[0].ResolveActiveProfile());

            vm.LoadPackFile(overlayPath, append: true);
            Assert.Equal(2, vm.LoadedPacks.Count);

            vm.SyncDefaultPackForMultispeed(4);
            Assert.Equal(2, vm.LoadedPacks.Count);
            Assert.EndsWith("Default_GM_8580.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("CustomOverlay.sidfont", vm.LoadedPacks[1].Path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("8580_4x", vm.ActiveStack.Packs[0].ResolveActiveProfile());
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
            string unifiedPack = Path.Combine(tempDir, "Default_GM_8580.sidfont");
            File.WriteAllBytes(customPack, []);
            File.WriteAllBytes(unifiedPack, []);

            // Custom pack via CHIPFORGE_DEFAULT_SIDFONT must win even though bundled Default_GM_8580.sidfont exists.
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, customPack);
            string? resolvedCustom = SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, unifiedPack, honorEnvOverride: true);
            Assert.NotNull(resolvedCustom);
            Assert.Equal(Path.GetFullPath(customPack), Path.GetFullPath(resolvedCustom));

            // Explicit UI speed switches (honorEnvOverride=false) must ignore the env override and resolve the unified default pack.
            string? resolvedOnSwitch = SidFontViewModel.ResolveDefaultPackPathForMultispeed(4, unifiedPack, honorEnvOverride: false);
            Assert.NotNull(resolvedOnSwitch);
            Assert.Equal(Path.GetFullPath(unifiedPack), Path.GetFullPath(resolvedOnSwitch));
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
            string bgPackPath = Path.Combine(tempDir, "Default_GM_8580.sidfont");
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
    public async Task AutoLoadKnownSidFontsCoreAsync_SwitchesProfileInMemoryWhenMultispeedChangesMidFlight()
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
                lock (loadedPaths)
                    loadedPaths.Add(path);

                firstLoadStarted.Set();
                releaseFirstLoad.Wait(TimeSpan.FromSeconds(10));
                var p1x = BuildMinimalPack("default_gm", "Default GM", 1);
                var p4x = BuildMinimalPack("default_gm", "Default GM", 4);
                return new SidFontFile
                {
                    Manifest = p1x.Manifest with { DefaultProfile = "8580_1x", Profiles = ["8580_1x", "8580_4x"] },
                    Bank = p1x.Bank,
                    ActiveProfile = "8580_1x",
                    ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["8580_1x"] = p1x.Bank,
                        ["8580_4x"] = p4x.Bank,
                    },
                };
            });

            Assert.True(firstLoadStarted.Wait(TimeSpan.FromSeconds(10)), "First background load did not start.");

            // Multispeed changes from 1x to 4x while the background load is still running.
            session.Multispeed = 4;
            releaseFirstLoad.Set();
            await autoLoadTask;

            Assert.Single(loadedPaths); // no redundant second disk load!
            Assert.EndsWith("Default_GM_8580.sidfont", loadedPaths[0], StringComparison.OrdinalIgnoreCase);
            Assert.Single(vm.LoadedPacks);
            Assert.EndsWith("Default_GM_8580.sidfont", vm.LoadedPacks[0].Path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("8580_4x", vm.ActiveStack.Packs[0].ResolveActiveProfile());
        }
        finally
        {
            releaseFirstLoad.Set();
            vm.Dispose();
            session.Shutdown();
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, prevEnv);
        }
    }

    [AvaloniaFact]
    public async Task AutoLoadKnownSidFontsCoreAsync_SwitchesInitialProfileWithoutMidFlightChange()
    {
        string? prevEnv = Environment.GetEnvironmentVariable(DefaultPackEnvVar);
        var session = new ProjectSession { Multispeed = 1 };
        var vm = new SidFontViewModel(session);
        try
        {
            Environment.SetEnvironmentVariable(DefaultPackEnvVar, null);
            await vm.AutoLoadKnownSidFontsCoreAsync(_ =>
            {
                var p1x = BuildMinimalPack("default_gm", "Default GM", 1);
                var p4x = BuildMinimalPack("default_gm", "Default GM", 4);
                return new SidFontFile
                {
                    Manifest = p4x.Manifest with { DefaultProfile = "8580_4x", Profiles = ["8580_1x", "8580_4x"] },
                    Bank = p4x.Bank,
                    ActiveProfile = "8580_4x",
                    ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["8580_1x"] = p1x.Bank,
                        ["8580_4x"] = p4x.Bank,
                    },
                };
            });

            Assert.Single(vm.LoadedPacks);
            Assert.Equal("8580_1x", vm.ActiveStack.Packs[0].ResolveActiveProfile());
        }
        finally
        {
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
            FormatVersion = SidFontArchive.FormatVersion,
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
