using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class SynthViewModel
{
    public async Task RefreshLiveSpectrogramAsync()
    {
        _liveSpecCts?.Cancel();
        _liveSpecCts?.Dispose();
        _liveSpecCts = null;

        if (Selected is not { } item)
        {
            LiveSpecVisual = null;
            LiveRefVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }
        var cts = new CancellationTokenSource();
        _liveSpecCts = cts;
        var ct = cts.Token;

        var ins = item.Def;
        var genome = PreviewAudioService.GetInstrumentGenome(ins.Id, ins);
        var filter = PreviewAudioService.GetInstrumentFilter(ins.Id);
        string chip = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        var layer = SidFontLayer.FromNative(in genome, in filter, chip);
        var tier = new SidFontTier
        {
            Kind = filter.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = [chip],
            NeedsFilter = filter.FiltEnabled != 0,
            Layers = [layer],
        };

        string? sf2Path = _session.HasSoundFont ? _session.SoundFontPath : null;
        bool isPerc = ins.IsAutotunedPerc || (ins.BaseProg is int bp && bp >= GmPrograms.PercTimpani);
        int? gmProg = isPerc ? 0 : ResolveGmProgramForInstrument(ins);
        int refPitch = isPerc ? (ResolvePercNoteForInstrument(ins) ?? 38) : 60;

        IsRenderingVisuals = true;
        try
        {
            var (vis, refVis) = await Task.Run(() =>
            {
                var (_, sidVis) = SidFontRenderer.RenderTierMonoAndVisual(tier, 60, 0.85f, 0.85f, ms);
                SidFontVisualRecord? sf2Vis = null;
                if (!string.IsNullOrWhiteSpace(sf2Path) && gmProg is int prog)
                {
                    float[] sf2Mono = SidFontRenderer.RenderSf2ReferenceMono(
                        sf2Path, prog, isPerc, refPitch, 0.85f,
                        SidFontRenderer.DefaultSampleRate, midiVelocity: 96, legato: false);
                    if (sf2Mono.Length > 0)
                        sf2Vis = SidFontVisuals.ComputeVisualRecord(sf2Mono, (int)SidFontRenderer.DefaultSampleRate);
                }
                return (sidVis, sf2Vis);
            }, ct);

            if (!ct.IsCancellationRequested && ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = vis;
                LiveRefVisual = refVis;
                VisualsUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection or SF2 change
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = null;
                LiveRefVisual = null;
                VisualsUpdated?.Invoke();
            }
            _session.NotifyMessage($"ERROR rendering spectrogram: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_liveSpecCts, cts))
                IsRenderingVisuals = false;
        }
    }

    private static int? ResolveGmProgramForInstrument(InstrumentDef ins)
    {
        if (ins.BaseProg is int bp and >= 0 and <= 127)
            return bp;

        foreach (var ev in PreviewAudioService.LastPreviewTimeline)
        {
            if (ev.SidInstId == ins.Id && ev.Prog is >= 0 and <= 127)
                return ev.Prog;
        }

        string name = ins.Name?.Trim() ?? "";
        if (name.Length == 0)
            return null;

        if (name.Length >= 3 && int.TryParse(name.AsSpan(0, 3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int prefixProg)
            && prefixProg is >= 0 and <= 127)
        {
            return prefixProg;
        }

        int? bestProg = null;
        int bestLen = 0;
        for (int p = 0; p < Catalog.GmNames.Length; p++)
        {
            string shortName = Catalog.GmShortName(p);
            if (shortName.Length > bestLen && name.Contains(shortName, StringComparison.OrdinalIgnoreCase))
            {
                bestLen = shortName.Length;
                bestProg = p;
            }
        }
        return bestProg;
    }

    private static int? ResolvePercNoteForInstrument(InstrumentDef ins)
    {
        foreach (var ev in PreviewAudioService.LastPreviewTimeline)
        {
            if (ev.SidInstId == ins.Id && ev.Pitch is >= 27 and <= 87)
                return ev.Pitch;
        }
        return ins.BaseProg switch
        {
            GmPrograms.PercTimpani => 47,
            GmPrograms.PercSnare => 38,
            GmPrograms.PercCymbal => 49,
            GmPrograms.PercHighBell => 56,
            GmPrograms.PercWoodblock => 76,
            GmPrograms.PercShaker => 70,
            GmPrograms.PercTambourine => 54,
            _ => 38,
        };
    }

    public async Task BuildFromSf2Async()
    {
        var progs = new List<int>();
        if (Sf2Prog1 >= 0) progs.Add(Sf2Prog1);
        if (Sf2Prog2 > 0) progs.Add(Sf2Prog2 - 1);
        if (Sf2Prog3 > 0) progs.Add(Sf2Prog3 - 1);
        if (progs.Count == 0) progs.Add(73);
        string name = string.Join("+", progs.Select(p => Catalog.GmShortName(p).Split(' ')[0]));

        bool is6581 = _session.Is6581;
        int ms = _session.Multispeed;
        double bright = _session.Brightness;
        string? sf2 = ProjectSession.NullIfBlank(_session.SoundFontPath);

        var before = CaptureSynthUndoState();
        IsBuildingSf2 = true;
        using var activity = _progress.Begin(
            status: Loc.Format("SynthBuildingSf2Status", name),
            isIndeterminate: true,
            animateScope: true,
            showInTaskbar: false,
            priority: ActivityPriority.Foreground);
        try
        {
            var built = await Task.Run(() => PreviewAudioService.BuildInstrumentFromSf2Progs(sf2, progs.ToArray(), name, is6581, ms, bright));
            if (built is null)
            {
                _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
                return;
            }
            RefreshInstruments();
            Select(built.Id);
            PushSynthUndo("Build SF2 Instrument", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBuildingSf2 = false;
        }
    }

    /// <summary>Renders the SID preview (runs autotune when enabled) and refreshes the instrument list.</summary>
    public async Task AutotuneAllAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing) return;
        var before = CaptureSynthUndoState();
        IsBusy = true;
        try
        {
            if (await _preview.AutotuneAndRefreshAsync())
                PushSynthUndo("Autotune All", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ───────────────────────────── Mix & Filter Optimization ─────────────────────────────

    private sealed class UiMixProgress(Action<MixOptimizationProgress> onReport) : IProgress<MixOptimizationProgress>
    {
        public void Report(MixOptimizationProgress value) => onReport(value);
    }

    public async Task OptimizeMixAndFiltersAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing)
            return;
        if (!_session.TryBuildOptions(out var opts, out string? error) || opts is null)
        {
            _session.NotifyMessage($"ERROR: {error ?? "Invalid conversion options."}");
            return;
        }

        var effort = SelectedMixEffort;
        var cts = new CancellationTokenSource();
        _mixOptCts?.Cancel();
        _mixOptCts?.Dispose();
        _mixOptCts = cts;

        var before = CaptureSynthUndoState();
        IsMixOptimizing = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var activity = _progress.Begin(
            status: Loc.Instance["MixOptStarting"],
            isIndeterminate: false,
            animateScope: true,
            showInTaskbar: true,
            priority: ActivityPriority.Foreground,
            onCancel: CancelMixOptimization);

        var progress = new UiMixProgress(p =>
        {
            if (!ReferenceEquals(_mixOptCts, cts))
                return;
            string stageLabel = FormatMixOptStage(p.Stage);
            int sec = (int)sw.Elapsed.TotalSeconds;
            string statusText = sec > 0
                ? $"{p.Percent} % · {stageLabel} ({sec} s)"
                : $"{p.Percent} % · {stageLabel}";
            activity.Report(status: statusText, percent: p.Percent, isIndeterminate: false);
        });

        bool preferTrackOverrides = PreferTrackOverrides;
        bool useLoadedOnly = UseLoadedInstrumentsOnly && HasInstruments;
        try
        {
            bool cancelled = await Task.Run(() =>
            {
                try
                {
                    PreviewAudioService.RunPostImportMixOptimization(opts, effort, progress, cts.Token, preferTrackOverrides, useLoadedOnly);
                    return false;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return true;
                }
            }, cts.Token);

            if (cancelled || cts.IsCancellationRequested)
            {
                _session.NotifyMessage(Loc.Instance["MixOptCancelled"]);
                return;
            }

            IsMixReportExpanded = true;
            RefreshMixOptimizationState();
            RefreshInstruments();
            await _preview.AutotuneAndRefreshAsync();
            _session.NotifyMessage(MixReportMetricsText);
            PushSynthUndo("Optimize Mix & Filters", before, CaptureSynthUndoState());
        }
        catch (OperationCanceledException)
        {
            _session.NotifyMessage(Loc.Instance["MixOptCancelled"]);
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR in Mix & Filter optimization: {ex.Message}");
        }
        finally
        {
            IsMixOptimizing = false;
            if (ReferenceEquals(_mixOptCts, cts))
                _mixOptCts = null;
            cts.Dispose();
        }
    }

    public void CancelMixOptimization() => _mixOptCts?.Cancel();

    public async Task ResetMixOptimizationOverlayAsync()
    {
        if (IsBusy || IsMixOptimizing)
            return;
        var before = CaptureSynthUndoState();
        IsBusy = true;
        try
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            RefreshMixOptimizationState();
            RefreshInstruments();
            if (_session.HasMidi)
                await _preview.AutotuneAndRefreshAsync();
            PushSynthUndo("Reset Mix Optimization", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task BuildComboSuggestionAsync(ComboSuggestionRowVm? row)
    {
        if (row is null || row.IsApplied || !_session.HasMidi || IsBusy || IsMixOptimizing)
            return;
        if (!_session.TryBuildOptions(out var opts, out string? error) || opts is null)
        {
            _session.NotifyMessage($"ERROR: {error ?? "Invalid conversion options."}");
            return;
        }

        var before = CaptureSynthUndoState();
        var effort = SelectedMixEffort;
        IsBusy = true;
        try
        {
            var built = await Task.Run(
                () => PreviewAudioService.BuildSongLocalCombo(opts, row.Model, effort, CancellationToken.None));
            if (built is null)
            {
                _session.NotifyMessage(Loc.Instance["MixOptComboBuildFailed"]);
                return;
            }

            row.Model = row.Model with { IsApplied = true, BuiltInstrumentId = built.InstrumentId };
            row.IsApplied = true;
            row.BuiltInstrumentId = built.InstrumentId;
            RefreshMixOptimizationState();
            RefreshInstruments();
            Select(built.InstrumentId);
            await _preview.AutotuneAndRefreshAsync();
            _session.NotifyMessage(Loc.Format("MixOptBuiltComboLog", built.InstrumentId, built.Instrument.Name));
            PushSynthUndo("Build Combo", before, CaptureSynthUndoState());
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR building combo instrument: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ExportComboToCustomSidFontAsync(string targetPath, int instId, IReadOnlyList<int>? comboProgs = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return;
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int multispeed = Math.Max(1, _session.Multispeed);
        try
        {
            await Task.Run(() => PreviewAudioService.ExportInstrumentToCustomSidFont(
                targetPath,
                instId,
                sidModel,
                multispeed,
                comboProgs));
            _session.NotifyMessage(Loc.Format("MixOptExportedSidFont", Path.GetFileName(targetPath), instId));
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR exporting .sidfont: {ex.Message}");
        }
    }

    public void RefreshMixOptimizationState()
    {
        var layer = PreviewAudioService.GetActiveMixOptimizationLayer();
        if (layer is not { IsActive: true, Report: { } report })
        {
            HasMixOptimizationOverlay = false;
            MixReportHeaderText = "";
            MixReportMetricsText = "";
            MixStatFiltersValue = "0";
            MixStatVolValue = "0";
            MixStatTiersValue = "0";
            MixStatSubVarsValue = "0";
            MixStatLossValue = FormatLossRange(0.0, 0.0);
            IsMixLossImproved = false;
            MixReportNoSf2Warning = null;
            if (ComboSuggestions.Count > 0)
                ComboSuggestions.Clear();
            OnPropertyChanged(nameof(HasComboSuggestions));
            OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
            OnPropertyChanged(nameof(MixComboSuggestionsLabel));
            return;
        }

        HasMixOptimizationOverlay = true;
        string effortLabel = (layer.Effort ?? "").Trim().ToLowerInvariant() switch
        {
            "standard" => Loc.Instance["MixOptEffortStandard"],
            "thorough" => Loc.Instance["MixOptEffortThorough"],
            _ => Loc.Instance["MixOptEffortFast"],
        };
        MixReportHeaderText = Loc.Format("MixOptReportHeader", effortLabel, report.ElapsedSeconds);
        MixReportMetricsText = Loc.Format(
            "MixOptReportMetrics",
            report.ResolvedFilterConflicts,
            report.ChipVolumeAdjustments,
            report.TierChanges,
            report.UnifiedSubVariants,
            report.BeforeMixLoss,
            report.AfterMixLoss);
        var culture = Loc.Instance.CurrentCulture;
        MixStatFiltersValue = report.ResolvedFilterConflicts.ToString(culture);
        MixStatVolValue = report.ChipVolumeAdjustments.ToString(culture);
        MixStatTiersValue = report.TierChanges.ToString(culture);
        MixStatSubVarsValue = report.UnifiedSubVariants.ToString(culture);
        MixStatLossValue = FormatLossRange(report.BeforeMixLoss, report.AfterMixLoss);
        IsMixLossImproved = report.AfterMixLoss + 0.0005 < report.BeforeMixLoss;
        MixReportNoSf2Warning = report.RanWithSf2 ? null : Loc.Instance["MixOptNoSf2Info"];

        var incoming = report.ComboSuggestions ?? [];
        bool sameIds = ComboSuggestions.Count == incoming.Count;
        if (sameIds)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                if (!string.Equals(ComboSuggestions[i].SuggestionId, incoming[i].SuggestionId, StringComparison.Ordinal))
                {
                    sameIds = false;
                    break;
                }
            }
        }

        if (sameIds)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                var s = incoming[i];
                var row = ComboSuggestions[i];
                row.Model = s;
                row.SavingsBadge = FormatVoiceSavingsBadge(s.EstimatedVoiceSavings);
                row.LocalizedReason = FormatComboReason(s);
                row.IsApplied = s.IsApplied;
                row.BuiltInstrumentId = s.BuiltInstrumentId;
            }
        }
        else
        {
            ComboSuggestions.Clear();
            foreach (var s in incoming)
                ComboSuggestions.Add(new ComboSuggestionRowVm(s, FormatVoiceSavingsBadge(s.EstimatedVoiceSavings), FormatComboReason(s)));
        }

        OnPropertyChanged(nameof(HasComboSuggestions));
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
        OnPropertyChanged(nameof(MixComboSuggestionsLabel));
    }

    private static string FormatLossRange(double before, double after)
    {
        var culture = Loc.Instance.CurrentCulture;
        return $"{before.ToString("F3", culture)} → {after.ToString("F3", culture)}";
    }

    private static string FormatVoiceSavingsBadge(int savings) =>
        savings == 1
            ? Loc.Instance["MixOptVoiceSavingsSingular"]
            : Loc.Format("MixOptVoiceSavingsPlural", savings);

    private static string FormatComboReason(ComboInstrumentSuggestion s)
    {
        if (s.OverlapRatio is not { } overlap)
            return s.Reason;

        string pct = $"{Math.Round(overlap * 100).ToString("0", Loc.Instance.CurrentCulture)} %";
        string voices = FormatVoiceSavingsBadge(s.EstimatedVoiceSavings);
        string core = !string.IsNullOrWhiteSpace(s.MatchedSidFontComboId)
            ? Loc.Format("MixOptComboReasonSidFont", s.MatchedSidFontComboId, pct, voices)
            : s.IsParallelInterval
                ? Loc.Format("MixOptComboReasonParallel", pct, voices)
                : Loc.Format("MixOptComboReasonRhythmic", pct, voices);

        return s.SavesFilterContention
            ? $"{core} · {Loc.Instance["MixOptComboFilterContention"]}"
            : core;
    }

    private static string FormatMixOptStage(string? stage) => (stage ?? "").Trim() switch
    {
        "Stage A" => Loc.Instance["MixOptStageA"],
        "Stage B" => Loc.Instance["MixOptStageB"],
        "Stage C1" => Loc.Instance["MixOptStageC1"],
        "Stage C2" => Loc.Instance["MixOptStageC2"],
        "Stage C3" => Loc.Instance["MixOptStageC3"],
        "Finalize" => Loc.Instance["MixOptStageFinalize"],
        "Done" => Loc.Instance["MixOptStageDone"],
        _ => Loc.Instance["MixOptStarting"],
    };
}
