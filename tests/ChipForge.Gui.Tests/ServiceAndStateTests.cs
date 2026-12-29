using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.Services.MediaTransport;
using ChipForge.Gui.State;
using ChipForge.Gui.Tests.Headless;
using ChipForge.Gui.ViewModels;
using Xunit;

namespace ChipForge.Gui.Tests;

[Collection("PreviewAudioService")]
public sealed class ServiceAndStateTests : IDisposable
{
    private readonly string _tempDir;

    public ServiceAndStateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_SvcTests_{Guid.NewGuid():N}");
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
    public async Task MainViewModel_RecentsUpdateThrottlePresetSyncAndUndoTips_WorkEndToEnd()
    {
        using var _ = new SettingsBackupScope();
        var vm = new MainViewModel();
        try
        {
            // 1. AddRecentFile: ignores null/non-existent, deduplicates case-insensitively, caps at 8
            vm.RecentFiles.Clear();
            vm.AddRecentFile(null);
            vm.AddRecentFile(Path.Combine(_tempDir, "does_not_exist.mid"));
            Assert.Empty(vm.RecentFiles);

            var files = new List<string>();
            for (int i = 0; i < 10; i++)
            {
                string f = Path.Combine(_tempDir, $"song_{i}.mid");
                File.WriteAllText(f, "MThd");
                files.Add(f);
                vm.AddRecentFile(f);
            }
            Assert.Equal(8, vm.RecentFiles.Count);
            Assert.Equal(Path.GetFullPath(files[9]), vm.RecentFiles[0]);
            Assert.Equal(Path.GetFullPath(files[2]), vm.RecentFiles[7]);

            // Re-adding an existing path moves it to the front without duplicating
            vm.AddRecentFile(files[4]);
            Assert.Equal(8, vm.RecentFiles.Count);
            Assert.Equal(Path.GetFullPath(files[4]), vm.RecentFiles[0]);

            // 2. CheckForUpdatesIfDueAsync respects AutoCheckUpdates == false and 24-hour window
            vm.AutoCheckUpdates = false;
            await vm.CheckForUpdatesIfDueAsync();
            Assert.False(vm.IsCheckingUpdates);
            Assert.False(vm.HasAvailableUpdate);

            vm.AutoCheckUpdates = true;
            var lastCheckField = typeof(MainViewModel).GetField("_lastUpdateCheckUtc", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(lastCheckField);
            lastCheckField!.SetValue(vm, DateTimeOffset.UtcNow);
            await vm.CheckForUpdatesIfDueAsync();
            Assert.False(vm.IsCheckingUpdates);

            // 3. PresetIndex <-> Session.ApplyPreset bidirectional sync
            vm.PresetIndex = 2; // Multi3
            Assert.Equal(ProjectSession.PresetMulti3, vm.Session.ActivePresetKey);
            vm.Session.ApplyPreset(ProjectSession.PresetRomBudget);
            Assert.Equal(3, vm.PresetIndex);

            // Out-of-range PresetIndex falls back to active session preset
            vm.PresetIndex = 99;
            Assert.Equal(3, vm.PresetIndex);

            // 4. UndoTip / RedoTip reflect UndoHistory changes
            vm.Session.UndoHistory.Clear();
            Assert.Equal(Loc.Instance["TrackerUndoTip"], vm.UndoTip);
            Assert.Equal(Loc.Instance["TrackerRedoTip"], vm.RedoTip);

            int val = 0;
            vm.Session.UndoHistory.Push(new DelegateUndoCommand("Tune Filter", () => val = 0, () => val = 1));
            val = 1;
            Assert.True(vm.CanUndo);
            Assert.False(vm.CanRedo);
            Assert.Equal(Loc.Format("UndoActionTipFmt", "Tune Filter"), vm.UndoTip);

            vm.Undo();
            Assert.Equal(0, val);
            Assert.False(vm.CanUndo);
            Assert.True(vm.CanRedo);
            Assert.Equal(Loc.Format("RedoActionTipFmt", "Tune Filter"), vm.RedoTip);

            vm.Redo();
            Assert.Equal(1, val);
            Assert.True(vm.CanUndo);
            Assert.False(vm.CanRedo);
        }
        finally
        {
            vm.Session.ClearDirty();
            vm.Shutdown();
        }
    }

    [Fact]
    public void LogService_ClassifiesFiltersExportsAndClears()
    {
        var log = new LogService();
        var errors = new List<LogLine>();
        log.ErrorLogged += e => errors.Add(e);

        log.Append("Plain info line\n  -> SNG: out.sng\nWARN: low headroom\n  -> Fidelity: notes kept 95%\nERROR: reloc failed\nERR: bad header");
        Assert.False(log.IsEmpty);
        Assert.Equal(1, log.WarningCount);
        Assert.Equal(2, log.ErrorCount);
        Assert.Equal(2, errors.Count);
        Assert.Equal(6, log.Visible.Count);
        Assert.Equal(LogLevel.Info, log.Visible[0].Level);
        Assert.True(log.Visible[1].IsSuccess);
        Assert.True(log.Visible[2].IsWarning);
        Assert.True(log.Visible[4].IsError);
        Assert.True(log.Visible[5].IsError);
        Assert.False(string.IsNullOrWhiteSpace(log.LastLine?.TimeText));

        log.WarnOnly = true;
        // Visible includes Warning, Error, and Fidelity lines
        Assert.Equal(4, log.Visible.Count);
        string visibleExport = log.ExportText(visibleOnly: true);
        Assert.DoesNotContain("Plain info line", visibleExport);
        Assert.Contains("Fidelity:", visibleExport);
        Assert.Contains("ERROR: reloc failed", visibleExport);

        string fullExport = log.ExportText(visibleOnly: false);
        Assert.Contains("Plain info line", fullExport);

        log.Clear();
        Assert.True(log.IsEmpty);
        Assert.Empty(log.Visible);
        Assert.Equal(0, log.WarningCount);
        Assert.Equal(0, log.ErrorCount);
        Assert.Null(log.LastLine);
    }

    [Fact]
    public void AppProgressService_HandlesPriorityPreemptionRestorationAndCancellation()
    {
        var svc = new AppProgressService();
        bool bgCancelled = false;
        bool fgCancelled = false;

        var bg = svc.Begin("Background job", isIndeterminate: false, animateScope: false, showInTaskbar: true,
            priority: ActivityPriority.Background, onCancel: () => bgCancelled = true);
        bg.Report(percent: 25.0);
        Assert.True(svc.IsActive);
        Assert.Equal("Background job", svc.StatusText);
        Assert.True(svc.HasTaskbarProgress);
        Assert.Equal(25.0, svc.TaskbarProgress);

        // Normal priority preempts Background
        var normal = svc.Begin("Normal job", isIndeterminate: true, animateScope: true, showInTaskbar: true,
            priority: ActivityPriority.Normal);
        Assert.Equal("Normal job", svc.StatusText);
        Assert.True(svc.IsIndeterminate);
        Assert.True(svc.HasScopeActivity);
        // Indeterminate Normal job is skipped for taskbar progress; Background determinate job remains visible there
        Assert.True(svc.HasTaskbarProgress);
        Assert.Equal(25.0, svc.TaskbarProgress);

        // Foreground preempts Normal
        var fg = svc.Begin("Foreground job", isIndeterminate: false, animateScope: false, showInTaskbar: true,
            priority: ActivityPriority.Foreground, onCancel: () => fgCancelled = true);
        fg.Report(percent: 80.0);
        Assert.Equal("Foreground job", svc.StatusText);
        Assert.Equal(80.0, svc.Progress);
        Assert.Equal(80.0, svc.TaskbarProgress);
        Assert.True(svc.CanCancel);

        // CancelActive targets the top foreground activity
        svc.CancelActive();
        Assert.True(fgCancelled);
        Assert.False(bgCancelled);

        // Disposing Foreground restores Normal
        fg.Dispose();
        fg.Dispose(); // idempotent
        Assert.Equal("Normal job", svc.StatusText);
        Assert.False(svc.CanCancel);

        // Disposing Normal restores Background
        normal.Dispose();
        Assert.Equal("Background job", svc.StatusText);
        Assert.True(svc.CanCancel);
        Assert.False(svc.HasScopeActivity);

        bg.Dispose();
        Assert.False(svc.IsActive);
        Assert.Equal("", svc.StatusText);
        Assert.False(svc.HasTaskbarProgress);
    }

    [Fact]
    public void UndoHistoryService_EnforcesMaxEntriesCoalescingExpiryAndClear()
    {
        var history = new UndoHistoryService();
        int value = 0;

        // Eviction cap at MaxEntries (100)
        for (int i = 1; i <= UndoHistoryService.MaxEntries + 15; i++)
        {
            int prev = i - 1;
            int next = i;
            history.Push(new DelegateUndoCommand($"Step {i}", () => value = prev, () => value = next));
            value = next;
        }
        int undoCount = 0;
        while (history.Undo()) undoCount++;
        Assert.Equal(UndoHistoryService.MaxEntries, undoCount);
        Assert.Equal(15, value); // oldest 15 were evicted

        history.Clear();
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);
        Assert.Null(history.UndoLabel);
        Assert.Null(history.RedoLabel);

        // PushCoalesced merges within windowMs
        int knob = 10;
        history.PushCoalesced("cutoff", "Cutoff 1", () => knob = 10, () => knob = 20, windowMs: 2000);
        knob = 20;
        history.PushCoalesced("cutoff", "Cutoff 2", () => knob = 20, () => knob = 35, windowMs: 2000);
        knob = 35;

        Assert.Equal("Cutoff 2", history.UndoLabel);
        Assert.True(history.Undo());
        Assert.Equal(10, knob);
        Assert.False(history.CanUndo); // coalesced into 1 entry

        // PushCoalesced with expired window creates a new entry
        history.Clear();
        history.PushCoalesced("res", "Res 1", () => knob = 1, () => knob = 2, windowMs: 1);
        Thread.Sleep(25);
        history.PushCoalesced("res", "Res 2", () => knob = 2, () => knob = 3, windowMs: 1);
        Assert.True(history.Undo());
        Assert.Equal(2, knob);
        Assert.True(history.Undo());
        Assert.Equal(1, knob);
    }

    [Fact]
    public async Task TaskExtensions_FireAndForget_LogsFaultedTaskErrors()
    {
        var tcs = new TaskCompletionSource<string>();
        Task faulted = Task.Run(() => throw new InvalidOperationException("boom"), TestContext.Current.CancellationToken);
        faulted.FireAndForget(msg => tcs.TrySetResult(msg), context: "TestCtx");

        string logged = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("[TestCtx] boom", logged);

        var tcsNoCtx = new TaskCompletionSource<string>();
        Task faultedNoCtx = Task.Run(() => throw new InvalidOperationException("plain"), TestContext.Current.CancellationToken);
        faultedNoCtx.FireAndForget(msg => tcsNoCtx.TrySetResult(msg));

        string loggedNoCtx = await tcsNoCtx.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("[Async] plain", loggedNoCtx);
    }

    [Fact]
    public void SidFontAuditionService_RendersMonoStereoSequencesAndEncodesWavHeader()
    {
        var tier = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = false,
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
                        Ad = 0x09,
                        Sr = 0xA8,
                        PtInit = 0x0800,
                        WtRows = [new SidFontWtRow(0x41, 0x00)],
                    },
                },
            ],
        };

        var (mono, visual) = SidFontAuditionService.RenderMonoAndVisual(tier, midiPitch: 60, gateSec: 0.12f, velocityDyn: 1.0f, multispeed: 1);
        Assert.NotEmpty(mono);
        Assert.NotNull(visual);
        Assert.Contains(mono, s => MathF.Abs(s) > 0.001f);

        float[] stereo = SidFontAuditionService.RenderStereoNote(tier, midiPitch: 60, gateSec: 0.12f, velocityDyn: 1.0f, multispeed: 1);
        Assert.NotEmpty(stereo);
        Assert.Equal(0, stereo.Length % 2);
        Assert.Contains(stereo, s => MathF.Abs(s) > 0.001f);

        Assert.Empty(SidFontAuditionService.RenderStereoSequence(tier, [], multispeed: 1));
        float[] seq = SidFontAuditionService.RenderStereoSequence(tier, [new SidSequenceNoteInput(StartSec: 0f, GateSec: 0.1f, MidiPitch: 60, VelocityDyn: 0.9f)], multispeed: 1);
        Assert.NotEmpty(seq);
        Assert.Equal(0, seq.Length % 2);

        Assert.Empty(SidFontAuditionService.RenderMultiTierStereoSequence([], [new SidSequenceNoteInput(StartSec: 0f, GateSec: 0.1f, MidiPitch: 60, VelocityDyn: 0.9f)], 1));
        float[] multi = SidFontAuditionService.RenderMultiTierStereoSequence([tier], [new SidSequenceNoteInput(StartSec: 0f, GateSec: 0.1f, MidiPitch: 60, VelocityDyn: 0.9f, TierIndex: 0)], multispeed: 1);
        Assert.NotEmpty(multi);

        // Verify EncodeStereoWav16 creates a valid 16-bit stereo RIFF/WAVE payload
        var encodeMethod = typeof(SidFontAuditionService).GetMethod("EncodeStereoWav16", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(encodeMethod);
        byte[] wav = Assert.IsType<byte[]>(encodeMethod!.Invoke(null, [stereo, (int)SidFontAuditionService.SampleRate]));
        Assert.Equal(44 + stereo.Length * 2, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));

        using var audition = new SidFontAuditionService();
        audition.PlayStereoPcm(stereo); // headless no-op due to CHIPFORGE_HEADLESS_AUDIO=1
        audition.Stop();
    }

    [Fact]
    public void HardwareTelemetryService_SamplesNonNegativeCpuAndDisposesCleanly()
    {
        using var telemetry = new HardwareTelemetryService();
        var s1 = telemetry.Sample();
        Thread.Sleep(25);
        var s2 = telemetry.Sample();

        Assert.InRange(s1.CpuPercent, 0.0, 100.0);
        Assert.InRange(s2.CpuPercent, 0.0, 100.0);
        if (s2.HasGpu)
        {
            Assert.False(string.IsNullOrWhiteSpace(s2.GpuName));
            Assert.InRange(s2.GpuPercent, 0.0, 100.0);
            Assert.True(s2.VramTotalMb >= s2.VramUsedMb);
        }

        telemetry.Dispose();
        telemetry.Dispose(); // idempotent
    }

    [AvaloniaFact]
    public async Task PickerFolderHelper_RemembersAndResolvesStartLocationWithBackupRestore()
    {
        string pickerStorePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ChipForge",
            "picker_dirs.json");
        bool existed = File.Exists(pickerStorePath);
        byte[]? backup = existed ? File.ReadAllBytes(pickerStorePath) : null;

        var cacheField = typeof(PickerFolderHelper).GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic);
        string subDir = Path.Combine(_tempDir, "picked_dir");
        string dummyFile = Path.Combine(subDir, "sample.mid");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(dummyFile, "MThd");

        var win = new Window { Width = 320, Height = 240 };
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            cacheField?.SetValue(null, null);

            string cat = $"test_cat_{Guid.NewGuid():N}";
            PickerFolderHelper.Remember(cat, ""); // ignored
            PickerFolderHelper.Remember(cat, dummyFile);

            var resolved = await PickerFolderHelper.GetStartLocationAsync(win.StorageProvider, cat);
            Assert.NotNull(resolved);
            Assert.Equal(Path.GetFullPath(subDir), Path.GetFullPath(resolved!.Path.LocalPath).TrimEnd(Path.DirectorySeparatorChar));

            // Fallback path when category has never been saved
            string fallbackCat = $"fallback_cat_{Guid.NewGuid():N}";
            var fallbackResolved = await PickerFolderHelper.GetStartLocationAsync(win.StorageProvider, fallbackCat, subDir);
            Assert.NotNull(fallbackResolved);
            Assert.Equal(Path.GetFullPath(subDir), Path.GetFullPath(fallbackResolved!.Path.LocalPath).TrimEnd(Path.DirectorySeparatorChar));
        }
        finally
        {
            win.Close();
            Dispatcher.UIThread.RunJobs();
            cacheField?.SetValue(null, null);
            try
            {
                if (existed && backup is not null)
                    File.WriteAllBytes(pickerStorePath, backup);
                else if (File.Exists(pickerStorePath))
                    File.Delete(pickerStorePath);
            }
            catch
            {
                // Ignore cleanup failure.
            }
        }
    }

    [AvaloniaFact]
    public void MediaTransportAndSingleInstancePipeName_LifecycleAndDeterminism()
    {
        string p1 = SingleInstanceCoordinator.BuildPerUserPipeName();
        string p2 = SingleInstanceCoordinator.BuildPerUserPipeName();
        Assert.Equal(p1, p2);
        Assert.StartsWith("ChipForgeStudio.SingleInstance.", p1, StringComparison.Ordinal);

        var win = new Window { Width = 300, Height = 200 };
        using var transport = MediaTransportServiceFactory.CreateDefault();
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();

            transport.Initialize(win);
            transport.UpdateLabels("Play", "Pause", "Stop", "Rewind");
            transport.UpdateState(isPlaying: true, hasMedia: true, title: "Test Song", positionSec: 1.5, durationSec: 12.0);
            transport.UpdateState(isPlaying: false, hasMedia: false, title: null, positionSec: 0.0, durationSec: 0.0);
        }
        finally
        {
            transport.Dispose();
            win.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
