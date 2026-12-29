using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Gui.Services;
using ChipForge.Gui.Shell;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;
using Xunit;

namespace ChipForge.Gui.Tests;

[Collection("PreviewAudioService")]
public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("v0.2.1", true)]
    [InlineData("v0.2.0-beta", true)]
    [InlineData("0.2.1", true)]
    [InlineData("V1.0.0", true)]
    [InlineData("sidfont-assets-v1", false)]
    [InlineData("sidfont-assets-v2", false)]
    [InlineData("SIDFONT-ASSETS-v99", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("nightly", false)]
    [InlineData("vnext", false)]
    public void IsAppReleaseTag_FiltersNonAppAndAssetTags(string? tag, bool expected)
    {
        Assert.Equal(expected, UpdateCheckService.IsAppReleaseTag(tag));
    }

    [Fact]
    public void SelectBestRelease_IgnoresAssetTagsAndDrafts_AndMatchesArchAndChannel()
    {
        const string json = """
            [
              {
                "tag_name": "sidfont-assets-v9",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/AndreR/chipforge-studio/releases/tag/sidfont-assets-v9",
                "assets": []
              },
              {
                "tag_name": "v0.9.0",
                "draft": true,
                "prerelease": false,
                "html_url": "https://github.com/AndreR/chipforge-studio/releases/tag/v0.9.0",
                "assets": []
              },
              {
                "tag_name": "v0.2.1-beta",
                "draft": false,
                "prerelease": true,
                "html_url": "https://github.com/AndreR/chipforge-studio/releases/tag/v0.2.1-beta",
                "assets": [
                  {
                    "name": "ChipForgeStudio-Setup-0.2.1-beta-win-x64.exe",
                    "browser_download_url": "https://github.com/AndreR/chipforge-studio/releases/download/v0.2.1-beta/ChipForgeStudio-Setup-0.2.1-beta-win-x64.exe"
                  },
                  {
                    "name": "ChipForgeStudio-Setup-0.2.1-beta-win-x64.exe.sha256",
                    "browser_download_url": "https://github.com/AndreR/chipforge-studio/releases/download/v0.2.1-beta/ChipForgeStudio-Setup-0.2.1-beta-win-x64.exe.sha256"
                  },
                  {
                    "name": "ChipForgeStudio-Setup-0.2.1-beta-win-arm64.exe",
                    "browser_download_url": "https://github.com/AndreR/chipforge-studio/releases/download/v0.2.1-beta/ChipForgeStudio-Setup-0.2.1-beta-win-arm64.exe"
                  },
                  {
                    "name": "ChipForgeStudio-Setup-0.2.1-beta-win-arm64.exe.sha256",
                    "browser_download_url": "https://github.com/AndreR/chipforge-studio/releases/download/v0.2.1-beta/ChipForgeStudio-Setup-0.2.1-beta-win-arm64.exe.sha256"
                  }
                ]
              }
            ]
            """;

        using var doc = JsonDocument.Parse(json);

        // Stable users do not see pre-release updates or sidfont-assets-* tags.
        var stableRes = UpdateCheckService.SelectBestRelease(doc.RootElement, "0.2.0", isWindows: true, Architecture.X64);
        Assert.False(stableRes.IsUpdateAvailable);
        Assert.Equal("0.2.0", stableRes.LatestVersion);

        // Pre-release users see v0.2.1-beta with matching win-x64 installer + SHA-256.
        var preX64 = UpdateCheckService.SelectBestRelease(doc.RootElement, "0.2.0-beta", isWindows: true, Architecture.X64);
        Assert.True(preX64.IsUpdateAvailable);
        Assert.Equal("0.2.1-beta", preX64.LatestVersion);
        Assert.EndsWith("-win-x64.exe", preX64.WindowsInstallerUrl);
        Assert.EndsWith("-win-x64.exe.sha256", preX64.WindowsSha256Url);

        // ARM64 Windows picks ARM64 installer + SHA-256.
        var preArm = UpdateCheckService.SelectBestRelease(doc.RootElement, "0.2.0-beta", isWindows: true, Architecture.Arm64);
        Assert.True(preArm.IsUpdateAvailable);
        Assert.EndsWith("-win-arm64.exe", preArm.WindowsInstallerUrl);
        Assert.EndsWith("-win-arm64.exe.sha256", preArm.WindowsSha256Url);
    }

    [Fact]
    public void SelectBestRelease_PreReleaseUserPrefersNewerStable()
    {
        const string json = """
            [
              {
                "tag_name": "v0.2.1-beta",
                "draft": false,
                "prerelease": true,
                "html_url": "https://github.com/AndreR/chipforge-studio/releases/tag/v0.2.1-beta",
                "assets": []
              },
              {
                "tag_name": "v0.2.1",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/AndreR/chipforge-studio/releases/tag/v0.2.1",
                "assets": []
              }
            ]
            """;

        using var doc = JsonDocument.Parse(json);
        var res = UpdateCheckService.SelectBestRelease(doc.RootElement, "0.2.0-beta", isWindows: false, Architecture.X64);
        Assert.True(res.IsUpdateAvailable);
        Assert.Equal("0.2.1", res.LatestVersion);
    }

    [AvaloniaFact]
    public void CleanProfile_DefaultsAutoCheckUpdatesTrue_AndSyncsAboutDialog()
    {
        string settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ChipForge",
            "settings.json");

        bool existed = File.Exists(settingsPath);
        byte[]? backup = existed ? File.ReadAllBytes(settingsPath) : null;
        if (existed) File.Delete(settingsPath);

        MainViewModel? vm = null;
        AboutDialog? dialog = null;
        try
        {
            vm = new MainViewModel();
            Assert.True(vm.AutoCheckUpdates);

            dialog = new AboutDialog(vm);
            dialog.Show();
            Dispatcher.UIThread.RunJobs();

            var updateSection = dialog.FindControl<StackPanel>("UpdateSection");
            var autoCheckBox = dialog.FindControl<CheckBox>("AutoCheckUpdatesBox");
            Assert.NotNull(updateSection);
            Assert.NotNull(autoCheckBox);
            Assert.True(updateSection!.IsVisible);
            Assert.True(autoCheckBox!.IsChecked);

            autoCheckBox.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.AutoCheckUpdates);

            vm.SaveSettings();
            var persisted = SettingsStore.Load();
            Assert.NotNull(persisted);
            Assert.False(persisted!.AutoCheckUpdates);

            dialog.Close();
            dialog = null;
            Dispatcher.UIThread.RunJobs();

            vm.Shutdown();
            vm = new MainViewModel();
            Assert.False(vm.AutoCheckUpdates);
        }
        finally
        {
            dialog?.Close();
            Dispatcher.UIThread.RunJobs();
            vm?.Shutdown();

            string? dir = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            if (existed && backup is not null)
                File.WriteAllBytes(settingsPath, backup);
            else if (File.Exists(settingsPath))
                File.Delete(settingsPath);
        }
    }
}
