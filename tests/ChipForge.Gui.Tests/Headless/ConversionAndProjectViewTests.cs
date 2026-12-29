using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChipForge.Core;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Services;
using ChipForge.Gui.ViewModels;
using ChipForge.Gui.Views;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed class ConversionAndProjectViewTests : IDisposable
{
    private readonly string _tempDir;

    public ConversionAndProjectViewTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_ConvProjTests_{Guid.NewGuid():N}");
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

    private static byte[] BuildSimpleMidi(byte[] notes)
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x00,
        };
        foreach (byte n in notes)
        {
            track.AddRange([0x00, 0x90, n, 0x64]);
            track.AddRange([0x83, 0x60, 0x80, n, 0x40]);
        }
        track.AddRange([0x00, 0xFF, 0x2F, 0x00]);

        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]);
        midi.AddRange(Encoding.ASCII.GetBytes("MTrk"));
        int len = track.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(track);
        return midi.ToArray();
    }

    [AvaloniaFact]
    public async Task BatchConvert_PopulatesBatchResultsRefreshesLocaleAndHandlesBatchRowClick()
    {
        using var _ = new SettingsBackupScope();
        string batchIn = Path.Combine(_tempDir, "batch_in");
        string batchOut = Path.Combine(_tempDir, "batch_out");
        Directory.CreateDirectory(batchIn);
        Directory.CreateDirectory(batchOut);

        string midiA = Path.Combine(batchIn, "alpha.mid");
        string midiB = Path.Combine(batchIn, "beta.mid");
        File.WriteAllBytes(midiA, BuildSimpleMidi([60, 64, 67]));
        File.WriteAllBytes(midiB, BuildSimpleMidi([62, 65, 69, 72]));

        var win = new MainWindow { Width = 1280, Height = 820 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Project;
            vm.Session.SetBatchInput(batchIn);
            vm.Session.OutputPath = batchOut;
            Dispatcher.UIThread.RunJobs();

            await vm.Conversion.ConvertAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.Conversion.HasBatchResults);
            Assert.Equal(2, vm.Conversion.BatchResults.Count);
            Assert.Contains("Batch complete: 2/2 succeeded.", vm.Log.ExportText(visibleOnly: false));

            // Test BatchResultRow.RefreshLocale on language switch
            var row0 = vm.Conversion.BatchResults[0];
            string durEn = row0.DurationText;
            Assert.False(string.IsNullOrWhiteSpace(durEn));
            Loc.Instance.SetLanguage("de");
            Dispatcher.UIThread.RunJobs();
            string durDe = row0.DurationText;
            Assert.Contains(",", durDe);
            Loc.Instance.SetLanguage("en");
            Dispatcher.UIThread.RunJobs();

            // Click rendered batch row button in ProjectView
            var projectView = win.GetVisualDescendants().OfType<ProjectView>().Single();
            var rowBtn = projectView.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => b.Tag is BatchResultRow);
            Assert.NotNull(rowBtn);

            vm.Actions.ConfirmDiscardChangesAsync = () => Task.FromResult(true);
            rowBtn!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var navDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (vm.ActiveWorkspace != Workspace.Tracks && DateTime.UtcNow < navDeadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(15);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(Workspace.Tracks, vm.ActiveWorkspace);
            Assert.False(vm.Session.HasUnsavedChanges);
            Assert.Equal(((BatchResultRow)rowBtn.Tag!).MidiPath, vm.Session.InputPath);
        }
        finally
        {
            Loc.Instance.SetLanguage("en");
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task ConversionController_CancelOverwriteCancelRunRamAdvisorAndActionStates_WorkCleanly()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "single.mid");
        string sngPath = Path.Combine(_tempDir, "single_out.sng");
        string sidPath = Path.Combine(_tempDir, "single_out.sid");
        string vsidPath = Path.Combine(_tempDir, "vsid.exe");
        string gt2Path = Path.Combine(_tempDir, "gt2.exe");
        File.WriteAllBytes(midiPath, BuildSimpleMidi([60, 64, 67, 72]));
        File.WriteAllText(sngPath, "existing");
        File.WriteAllText(sidPath, "PSID");
        File.WriteAllText(vsidPath, "stub");
        File.WriteAllText(gt2Path, "stub");

        var win = new MainWindow { Width = 1280, Height = 820 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            var conv = vm.Conversion;
            vm.Session.SetMidiInput(midiPath);
            vm.Session.OutputPath = sngPath;

            // 1. ConfirmOverwriteAsync returning false cancels before starting
            conv.ConfirmOverwriteAsync = _ => Task.FromResult(false);
            await conv.ConvertAsync();
            Assert.Equal(Loc.Instance["StatusCancelled"], conv.StatusText);

            // 2. Active Cancel() stops an in-flight batch conversion cleanly
            conv.ConfirmOverwriteAsync = _ => Task.FromResult(true);
            string cancelBatch = Path.Combine(_tempDir, "cancel_batch");
            Directory.CreateDirectory(cancelBatch);
            for (int i = 0; i < 6; i++)
                File.WriteAllBytes(Path.Combine(cancelBatch, $"track_{i}.mid"), BuildSimpleMidi([60, 62, 64, 65, 67, 69, 71, 72]));
            vm.Session.SetBatchInput(cancelBatch);
            vm.Session.OutputPath = Path.Combine(_tempDir, "cancel_out");

            var convertTask = conv.ConvertAsync();
            var startDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!conv.IsConverting && !convertTask.IsCompleted && DateTime.UtcNow < startDeadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(5);
            }
            conv.Cancel();
            await convertTask;
            Assert.False(conv.IsConverting);
            Assert.True(
                conv.StatusText == Loc.Instance["StatusCancelled"] || conv.BatchResults.Count < 6,
                $"Expected cancellation or partial batch (<6), got status='{conv.StatusText}', results={conv.BatchResults.Count}");

            // 3. RefreshActionStates toggles CanPlayVsid/CanOpenGt2/CanPlayU64/CanExportPrg/CanPlayAny
            vm.Session.SetMidiInput(midiPath);
            vm.Session.OutputPath = sngPath;
            conv.LastSidPath = sidPath;
            conv.LastSngPath = sngPath;
            vm.Session.VsidPath = vsidPath;
            vm.Session.Gt2ExePath = gt2Path;
            vm.Session.Ultimate64Host = "192.168.1.64";
            conv.RefreshActionStates();

            Assert.True(conv.CanExportPrg);
            Assert.True(conv.CanPlayVsid);
            Assert.True(conv.CanOpenGt2);
            Assert.True(conv.CanPlayU64);
            Assert.True(conv.CanPlayAny);

            vm.Session.VsidPath = Path.Combine(_tempDir, "missing_vsid.exe");
            vm.Session.Gt2ExePath = "";
            vm.Session.Ultimate64Host = "";
            conv.RefreshActionStates();
            Assert.False(conv.CanPlayVsid);
            Assert.False(conv.CanOpenGt2);
            Assert.False(conv.CanPlayU64);
            Assert.False(conv.CanPlayAny);

            // 4. RAM Advisor: BuildRamAdvisor & ApplyRamAdviceAsync actions
            vm.Session.MaxRamBytesText = "512";
            vm.Session.StrophesIndex = 3;
            vm.Session.ReverbIndex = 1;
            vm.Session.AccompanyModeIndex = 0;
            Assert.True(vm.Session.TryBuildOptions(out var opts, out string? _optErr) && opts is not null);

            var buildAdvisorMethod = typeof(ConversionController).GetMethod("BuildRamAdvisor", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(buildAdvisorMethod);
            buildAdvisorMethod!.Invoke(conv, [opts!, 4096]);

            Assert.True(conv.ShowRamAdvisor);
            Assert.Contains(conv.RamAdvices, a => a.IsAutoFit);
            Assert.Contains(conv.RamAdvices, a => a.Action == RamSuggestionAction.ReduceStrophesTo2);
            Assert.Contains(conv.RamAdvices, a => a.Action == RamSuggestionAction.DisableStrophes);
            Assert.Contains(conv.RamAdvices, a => a.Action == RamSuggestionAction.DisableReverb);
            Assert.Contains(conv.RamAdvices, a => a.Action == RamSuggestionAction.DisableAccompaniment);

            var reduceAdv = conv.RamAdvices.First(a => a.Action == RamSuggestionAction.ReduceStrophesTo2);
            await conv.ApplyRamAdviceAsync(reduceAdv);
            Assert.Equal(2, vm.Session.StrophesIndex);
            Assert.False(conv.ShowRamAdvisor);

            await conv.ApplyRamAdviceAsync(new RamAdvice("No strophes", RamSuggestionAction.DisableStrophes, false));
            Assert.Equal(1, vm.Session.StrophesIndex);

            await conv.ApplyRamAdviceAsync(new RamAdvice("No reverb", RamSuggestionAction.DisableReverb, false));
            Assert.Equal(2, vm.Session.ReverbIndex);

            await conv.ApplyRamAdviceAsync(new RamAdvice("No accompany", RamSuggestionAction.DisableAccompaniment, false));
            Assert.Equal(2, vm.Session.AccompanyModeIndex);

            // Auto-fit path runs cleanly without crashing (succeeds or logs unable-to-fit)
            await conv.ApplyRamAdviceAsync(new RamAdvice("Auto-Fit", null, true));
            Assert.False(conv.IsAutoFitting);
        }
        finally
        {
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void ProjectView_FormatsMidiStatsWithCultureAndUpdatesFidelityBadgeAndRamMeter()
    {
        using var _ = new SettingsBackupScope();
        string midiPath = Path.Combine(_tempDir, "stats.mid");
        File.WriteAllBytes(midiPath, BuildSimpleMidi([60, 64, 67, 72]));

        var win = new MainWindow { Width = 1280, Height = 820 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            var vm = win.ViewModel;
            vm.ActiveWorkspace = Workspace.Project;
            vm.Session.SetMidiInput(midiPath);
            Dispatcher.UIThread.RunJobs();

            var projectView = win.GetVisualDescendants().OfType<ProjectView>().Single();
            var tracksText = projectView.FindControl<TextBlock>("MidiStatTracksText")!;
            var bpmText = projectView.FindControl<TextBlock>("MidiStatBpmText")!;
            var fidelityBadge = projectView.FindControl<Border>("ResultFidelityBadge")!;
            var retentionMeter = projectView.FindControl<MeterBar>("FidelityRetentionMeter")!;
            var ramMeter = projectView.FindControl<MeterBar>("RamMeter")!;

            Assert.Contains("120.0 BPM", bpmText.Text);
            Assert.False(string.IsNullOrWhiteSpace(tracksText.Text));

            Loc.Instance.SetLanguage("de");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("120,0 BPM", bpmText.Text);
            Loc.Instance.SetLanguage("en");
            Dispatcher.UIThread.RunJobs();

            // Fidelity badge class thresholds: ok (>=90%), warn (60..89%), error (<60%)
            vm.Conversion.LastFidelity = new ConversionFidelityReport
            {
                NoteRetention = 0.95,
                RelocatedBytes = 2000,
                FootprintBytes = 1200,
                RamBudgetBytes = 4096,
            };
            vm.Conversion.LastRamLimit = 4096;
            vm.Conversion.LastRelocatedBytes = 2000;
            Dispatcher.UIThread.RunJobs();

            Assert.True(fidelityBadge.IsVisible);
            Assert.Contains("ok", fidelityBadge.Classes);
            Assert.DoesNotContain("warn", fidelityBadge.Classes);
            Assert.DoesNotContain("error", fidelityBadge.Classes);
            Assert.Equal(95.0, retentionMeter.Value, 1);
            Assert.True(ramMeter.IsVisible);
            Assert.Equal(4096, ramMeter.Maximum);
            Assert.Equal(2000, ramMeter.Value);

            vm.Conversion.LastFidelity = new ConversionFidelityReport
            {
                NoteRetention = 0.75,
                RelocatedBytes = 2000,
                FootprintBytes = 1200,
                RamBudgetBytes = 4096,
            };
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("warn", fidelityBadge.Classes);
            Assert.DoesNotContain("ok", fidelityBadge.Classes);

            vm.Conversion.LastFidelity = new ConversionFidelityReport
            {
                NoteRetention = 0.40,
                RelocatedBytes = 2000,
                FootprintBytes = 1200,
                RamBudgetBytes = 4096,
            };
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("error", fidelityBadge.Classes);
            Assert.DoesNotContain("warn", fidelityBadge.Classes);
        }
        finally
        {
            Loc.Instance.SetLanguage("en");
            PreviewAudioService.Stop();
            PreviewAudioService.ClearSidInstruments();
            win.ViewModel.Session.ClearDirty();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
