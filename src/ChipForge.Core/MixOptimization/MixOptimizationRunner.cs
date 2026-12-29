using System.Globalization;
using ChipForge.Core.Autotune;

namespace ChipForge.Core.MixOptimization;

internal sealed class MixOverlayAutotuneHook(
    AutotuneResult overlay,
    SongTables? overlayTables,
    IReadOnlyList<InstrumentDef>? overlayInstruments) : IAutotuneHook
{
    public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
    {
        if (overlayTables is not null)
            request.Tables.CopyFrom(overlayTables);

        if (overlayInstruments is { Count: > 0 })
        {
            int maxId = overlayInstruments.Max(i => i.Id);
            request.Instruments.Clear();
            for (int id = 1; id <= maxId; id++)
                request.Instruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
            foreach (var ins in overlayInstruments)
            {
                if (ins.Id >= 1 && ins.Id <= request.Instruments.Count)
                    request.Instruments[ins.Id - 1] = ins.Clone();
            }
        }

        // Ensure InstMap has fallback program mappings from overlayInstruments if empty (e.g. after .chipforge reload).
        var effInstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(overlay.InstMap);
        if (effInstMap.Count == 0 && overlayInstruments is { Count: > 0 })
        {
            var secondaryIds = new HashSet<int>();
            foreach (var ins in overlayInstruments)
            {
                if (ins.DualLayerInstId > 0) secondaryIds.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                    foreach (var ex in ins.ExtraLayers)
                        if (ex.InstId > 0) secondaryIds.Add(ex.InstId);
            }
            foreach (var ins in overlayInstruments)
            {
                if (ins.BaseProg is int bp && !secondaryIds.Contains(ins.Id) && !ins.IsSongLocalCombo)
                {
                    string pk = bp.ToString(CultureInfo.InvariantCulture);
                    effInstMap.TryAdd((null, pk, null, null, null), ins.Id);
                }
            }
        }

        // Detect grid or strophe count changes (e.g. Pipeline 2800/12000 grid, gridTry, Tier 2, or RamBudgetAdvisor.TryAutoFit).
        // If event count or total row span diverged, drop shifted ev.Id keys (falling back to ProgKey InstMap)
        // and proportionally rescale Sections and ChipMasterVolTimeline to the active row span.
        int reqMaxRow = request.ActiveCleanEvents.Count > 0 ? request.ActiveCleanEvents.Max(e => e.R1) : 1;
        int ovMaxRow = overlay.Sections.Count > 0 ? overlay.Sections[^1].R1 : reqMaxRow;
        bool eventIdsAligned = overlay.EventInstMap is { Count: > 0 } eim
            && request.ActiveCleanEvents.Count > 0
            && Math.Abs(eim.Count - request.ActiveCleanEvents.Count) <= Math.Max(2, request.ActiveCleanEvents.Count / 20)
            && Math.Abs(reqMaxRow - ovMaxRow) <= Math.Max(4, ovMaxRow / 10);

        if (eventIdsAligned && effInstMap.Count == overlay.InstMap.Count)
            return overlay;

        double rowScale = ovMaxRow > 0 ? reqMaxRow / (double)ovMaxRow : 1.0;
        var rescaledSections = overlay.Sections
            .Select(s => (
                R0: Math.Clamp((int)Math.Round(s.R0 * rowScale), 0, Math.Max(0, reqMaxRow - 1)),
                R1: Math.Clamp((int)Math.Round(s.R1 * rowScale), 1, Math.Max(1, reqMaxRow))))
            .ToList();
        Dictionary<(int ChipIdx, int Row), byte>? rescaledVols = null;
        if (overlay.ChipMasterVolTimeline is { Count: > 0 } cvol)
        {
            rescaledVols = [];
            foreach (var ((chip, r), vol) in cvol)
            {
                int nr = Math.Clamp((int)Math.Round(r * rowScale), 0, Math.Max(0, reqMaxRow - 1));
                rescaledVols[(chip, nr)] = vol;
            }
        }

        return new AutotuneResult
        {
            InstMap = effInstMap,
            EventInstMap = eventIdsAligned ? overlay.EventInstMap : null,
            Sections = rescaledSections,
            ChipAffinityMap = overlay.ChipAffinityMap,
            SectionFtPtrs = overlay.SectionFtPtrs,
            SectionFtPtrsByChip = overlay.SectionFtPtrsByChip,
            PercInstMap = overlay.PercInstMap,
            LufsProfiles = overlay.LufsProfiles,
            DryTwinMap = overlay.DryTwinMap,
            PhraseDryTwinTracksByChip = overlay.PhraseDryTwinTracksByChip,
            ChipMasterVolTimeline = rescaledVols,
            ResidualAttenInstIds = overlay.ResidualAttenInstIds,
            State = overlay.State,
        };
    }
}

internal sealed class RestoredLayerAutotuneHook(
    IAutotuneHook? inner,
    ProjectMixOptimizationLayer layer) : IAutotuneHook
{
    public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
    {
        var baseRes = inner?.AutotuneSongInstruments(request) ?? new AutotuneResult();
        var volTimeline = baseRes.ChipMasterVolTimeline is not null
            ? new Dictionary<(int ChipIdx, int Row), byte>(baseRes.ChipMasterVolTimeline)
            : new Dictionary<(int ChipIdx, int Row), byte>();
        foreach (var dec in layer.PhraseDecisions)
        {
            foreach (var (chipIdx, vol) in dec.ChipMasterVols)
                volTimeline[(chipIdx, dec.StartRow)] = Math.Clamp(vol, (byte)1, (byte)15);
        }
        return new AutotuneResult
        {
            InstMap = baseRes.InstMap,
            EventInstMap = baseRes.EventInstMap,
            Sections = baseRes.Sections,
            ChipAffinityMap = baseRes.ChipAffinityMap,
            SectionFtPtrs = baseRes.SectionFtPtrs,
            SectionFtPtrsByChip = baseRes.SectionFtPtrsByChip,
            PercInstMap = baseRes.PercInstMap,
            LufsProfiles = baseRes.LufsProfiles,
            DryTwinMap = baseRes.DryTwinMap,
            PhraseDryTwinTracksByChip = baseRes.PhraseDryTwinTracksByChip,
            ChipMasterVolTimeline = volTimeline.Count > 0 ? volTimeline : null,
            ResidualAttenInstIds = baseRes.ResidualAttenInstIds,
            State = baseRes.State,
        };
    }
}

internal sealed class CapturingAutotuneHook(IAutotuneHook? inner) : IAutotuneHook
{
    public IReadOnlyList<QuantizedEvent> CapturedCleanEvents { get; private set; } = [];
    public IReadOnlyList<QuantizedEvent> CapturedPercEvents { get; private set; } = [];
    public AutotuneResult? CapturedResult { get; private set; }

    public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
    {
        CapturedCleanEvents = request.ActiveCleanEvents.Select(e => e.Clone()).ToList();
        CapturedPercEvents = request.PercEvents.Select(e => e.Clone()).ToList();
        var res = inner?.AutotuneSongInstruments(request) ?? new AutotuneResult();
        CapturedResult = res;
        return res;
    }
}

/// <summary>
/// Stateless runner and overlay-hook factory for post-import <see cref="SongMixPostOptimizer"/> execution,
/// allowing headless pipelines and CLI tools to run mix optimization without mutating <see cref="PreviewAudioService"/>.
/// </summary>
public static class MixOptimizationRunner
{
    public sealed record StatelessMixRunOutput(
        MixOptimizationResult Result,
        IAutotuneHook OverlayHook);

    /// <summary>
    /// Statelessly runs post-import mix optimization for <paramref name="opts"/> and returns both the
    /// optimization result and a ready-to-use <see cref="IAutotuneHook"/> for <see cref="ConversionPipeline"/>.
    /// </summary>
    public static StatelessMixRunOutput RunPostImport(
        ConversionOptions opts,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        IProgress<MixOptimizationProgress>? progress = null,
        CancellationToken ct = default,
        bool preferTrackOverrides = true)
    {
        ArgumentNullException.ThrowIfNull(opts);
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            throw new InvalidOperationException("Post-import Mix Optimization requires an active MIDI song.");

        ct.ThrowIfCancellationRequested();

        var arr = SidAllocationPreparer.ArrangeMidiForAllocation(opts, suppressAuto: false);
        IAutotuneHook? baseHook = ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        CapturingAutotuneHook? captureHook = (arr.UseAutotunePipeline && baseHook is not null)
            ? new CapturingAutotuneHook(baseHook)
            : null;

        var baselinePrep = SidAllocationPreparer.PrepareCore(
            opts, arr, captureHook ?? baseHook, captureHook is not null || arr.UseAutotunePipeline);
        var baselineInstruments = baselinePrep.Alloc.Instruments;
        var baselineTables = baselinePrep.Alloc.Tables;

        var (cleanEvents, percEvents) = ExtractCleanAndPercEvents(arr, captureHook);

        var request = BuildRequest(
            opts, arr, cleanEvents, percEvents, baselineInstruments, baselineTables,
            captureHook?.CapturedResult, effort, preferTrackOverrides, useLoadedInstrumentsOnly: false);

        var result = SongMixPostOptimizer.Optimize(request, progress, ct);
        var hook = CreateOverlayHook(result.AutotuneResult, result.Tables, result.Instruments);
        return new StatelessMixRunOutput(result, hook);
    }

    public static IAutotuneHook CreateOverlayHook(
        AutotuneResult overlay,
        SongTables? overlayTables,
        IReadOnlyList<InstrumentDef>? overlayInstruments)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        return new MixOverlayAutotuneHook(
            CloneAutotuneResult(overlay),
            overlayTables?.Clone(),
            overlayInstruments?.Select(i => i.Clone()).ToList());
    }

    internal static IAutotuneHook CreateRestoredLayerHook(IAutotuneHook? inner, ProjectMixOptimizationLayer layer) =>
        new RestoredLayerAutotuneHook(inner, layer);

    internal static (IReadOnlyList<QuantizedEvent> Clean, IReadOnlyList<QuantizedEvent> Perc) ExtractCleanAndPercEvents(
        ArrangedMidiData arr,
        CapturingAutotuneHook? captureHook)
    {
        if (captureHook is not null && captureHook.CapturedCleanEvents.Count > 0)
            return (captureHook.CapturedCleanEvents, captureHook.CapturedPercEvents);

        var clean = new List<QuantizedEvent>();
        var perc = new List<QuantizedEvent>();
        foreach (var ev in arr.QEvs)
        {
            if (ev.R1 <= ev.R0)
                continue;
            if (ev.IsDrum || ev.RawDrumNote.HasValue || GmPrograms.AllPercProgs.Contains(ev.Prog))
                perc.Add(ev.Clone());
            else
                clean.Add(ev.Clone());
        }
        for (int i = 0; i < clean.Count; i++)
            clean[i].Id = i;
        return (clean, perc);
    }

    internal static MixOptimizationRequest BuildRequest(
        ConversionOptions opts,
        ArrangedMidiData arr,
        IReadOnlyList<QuantizedEvent> cleanEvents,
        IReadOnlyList<QuantizedEvent> percEvents,
        IReadOnlyList<InstrumentDef> baselineInstruments,
        SongTables baselineTables,
        AutotuneResult? baselineAutotuneResult,
        MixOptimizationEffort effort,
        bool preferTrackOverrides,
        bool useLoadedInstrumentsOnly)
    {
        return new MixOptimizationRequest
        {
            ActiveCleanEvents = cleanEvents,
            PercEvents = percEvents,
            Instruments = baselineInstruments.Select(i => i.Clone()).ToList(),
            Tables = baselineTables.Clone(),
            BaselineAutotuneResult = baselineAutotuneResult,
            SecPerRow = arr.SecPerRow,
            BarRows = arr.Meter.BarRows,
            TotalRows = arr.TotRows,
            NumSids = arr.NumSids,
            SidModel = arr.ChipModels[0],
            SidModels = arr.ChipModels,
            Multispeed = Math.Max(1, arr.Ms),
            Brightness = opts.Brightness,
            FilterRouting = opts.FilterRouting.ToCliString(),
            Layering = opts.Layering,
            SoundFontPath = opts.SoundFontPath,
            SidFontStack = useLoadedInstrumentsOnly ? null : arr.SidFontStack,
            TrackOverrides = opts.TrackOverrides,
            Effort = effort,
            StereoStage = opts.StereoStage,
            NoMasterVol = opts.NoMasterVol,
            AudibilityMode = opts.AudibilityMode,
            VideoStandard = opts.VideoStandard,
            MaxRamBytes = opts.MaxRamBytes,
            VoiceAlloc = opts.VoiceAlloc,
            PreferTrackOverrides = preferTrackOverrides,
            UseLoadedInstrumentsOnly = useLoadedInstrumentsOnly,
            EnableComboSuggestions = !useLoadedInstrumentsOnly,
            EnableSf2PostOptimization = !string.IsNullOrWhiteSpace(opts.SoundFontPath) && File.Exists(opts.SoundFontPath),
        };
    }

    internal static AutotuneResult ReconstructAutotuneOverlayFromLayer(ProjectMixOptimizationLayer layer)
    {
        var sections = layer.PhraseDecisions.Count > 0
            ? layer.PhraseDecisions.Select(d => (d.StartRow, d.EndRow)).ToList()
            : [];

        var volTimeline = new Dictionary<(int ChipIdx, int Row), byte>();
        if (layer.ChipMasterVolTimeline is { Count: > 0 } cmvList)
        {
            foreach (var entry in cmvList)
                volTimeline[(entry.ChipIdx, entry.Row)] = Math.Clamp(entry.Vol, (byte)1, (byte)15);
        }
        else
        {
            foreach (var dec in layer.PhraseDecisions)
            {
                foreach (var (chipIdx, vol) in dec.ChipMasterVols)
                    volTimeline[(chipIdx, dec.StartRow)] = Math.Clamp(vol, (byte)1, (byte)15);
            }
        }

        Dictionary<int, Dictionary<int, int>>? secFtByChip = null;
        if (layer.SectionFtPtrsByChip is { Count: > 0 } rawByChip)
        {
            secFtByChip = rawByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value));
        }
        else if (layer.PhraseDecisions.Count > 0)
        {
            var built = new Dictionary<int, Dictionary<int, int>>();
            for (int pIdx = 0; pIdx < layer.PhraseDecisions.Count; pIdx++)
            {
                foreach (var (chipIdx, ftPtr) in layer.PhraseDecisions[pIdx].ChipFtPtrs)
                {
                    if (ftPtr <= 0)
                        continue;
                    if (!built.TryGetValue(chipIdx, out var map))
                    {
                        map = [];
                        built[chipIdx] = map;
                    }
                    map[pIdx] = ftPtr;
                }
            }
            if (built.Count > 0)
                secFtByChip = built;
        }

        Dictionary<int, int>? secFtPtrs = null;
        if (secFtByChip is not null && secFtByChip.TryGetValue(0, out var chip0Ft) && chip0Ft.Count > 0)
            secFtPtrs = new Dictionary<int, int>(chip0Ft);

        Dictionary<(int SecId, string ProgKey), int>? chipAffinity = null;
        if (layer.ChipAffinityMap is { Count: > 0 } affList)
        {
            chipAffinity = [];
            foreach (var entry in affList)
                chipAffinity[(entry.SecId, entry.ProgKey)] = entry.ChipIdx;
        }

        return new AutotuneResult
        {
            EventInstMap = layer.EventInstMap is not null ? new Dictionary<int, int>(layer.EventInstMap) : null,
            Sections = sections,
            ChipAffinityMap = chipAffinity,
            SectionFtPtrs = secFtPtrs,
            SectionFtPtrsByChip = secFtByChip,
            PercInstMap = layer.PercInstMap is not null ? new Dictionary<int, int>(layer.PercInstMap) : null,
            LufsProfiles = layer.LufsProfiles is { Count: > 0 } lp
                ? new Dictionary<string, LoudnessProfileEntry>(lp, StringComparer.Ordinal)
                : null,
            DryTwinMap = layer.DryTwinMap is { Count: > 0 } dtm
                ? dtm.ToDictionary(kv => kv.Key, kv => new Stage3Fx.DryTwinFallback(kv.Value.DryInstId, kv.Value.FilterDeprivationCost))
                : null,
            ChipMasterVolTimeline = volTimeline.Count > 0 ? volTimeline : null,
        };
    }

    internal static AutotuneResult CloneAutotuneResult(AutotuneResult src) => new()
    {
        InstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(src.InstMap),
        EventInstMap = src.EventInstMap is not null ? new Dictionary<int, int>(src.EventInstMap) : null,
        Sections = [.. src.Sections],
        ChipAffinityMap = src.ChipAffinityMap is not null
            ? new Dictionary<(int SecId, string ProgKey), int>(src.ChipAffinityMap)
            : null,
        SectionFtPtrs = src.SectionFtPtrs is not null ? new Dictionary<int, int>(src.SectionFtPtrs) : null,
        SectionFtPtrsByChip = src.SectionFtPtrsByChip is not null
            ? src.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
            : null,
        PercInstMap = src.PercInstMap is not null ? new Dictionary<int, int>(src.PercInstMap) : null,
        LufsProfiles = src.LufsProfiles is not null
            ? new Dictionary<string, LoudnessProfileEntry>(src.LufsProfiles, StringComparer.Ordinal)
            : null,
        DryTwinMap = src.DryTwinMap is not null
            ? new Dictionary<int, Stage3Fx.DryTwinFallback>(src.DryTwinMap)
            : null,
        PhraseDryTwinTracksByChip = src.PhraseDryTwinTracksByChip is not null
            ? src.PhraseDryTwinTracksByChip.ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value))
            : null,
        ChipMasterVolTimeline = src.ChipMasterVolTimeline is not null
            ? new Dictionary<(int ChipIdx, int Row), byte>(src.ChipMasterVolTimeline)
            : null,
        ResidualAttenInstIds = src.ResidualAttenInstIds is not null
            ? new HashSet<int>(src.ResidualAttenInstIds)
            : null,
        State = src.State,
    };

    internal static AutotuneResult WithEventInstMap(AutotuneResult src, Dictionary<int, int>? eventInstMap) => new()
    {
        InstMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(src.InstMap),
        EventInstMap = eventInstMap,
        Sections = [.. src.Sections],
        ChipAffinityMap = src.ChipAffinityMap is not null
            ? new Dictionary<(int SecId, string ProgKey), int>(src.ChipAffinityMap)
            : null,
        SectionFtPtrs = src.SectionFtPtrs is not null ? new Dictionary<int, int>(src.SectionFtPtrs) : null,
        SectionFtPtrsByChip = src.SectionFtPtrsByChip is not null
            ? src.SectionFtPtrsByChip.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
            : null,
        PercInstMap = src.PercInstMap is not null ? new Dictionary<int, int>(src.PercInstMap) : null,
        LufsProfiles = src.LufsProfiles is not null
            ? new Dictionary<string, LoudnessProfileEntry>(src.LufsProfiles, StringComparer.Ordinal)
            : null,
        DryTwinMap = src.DryTwinMap is not null
            ? new Dictionary<int, Stage3Fx.DryTwinFallback>(src.DryTwinMap)
            : null,
        PhraseDryTwinTracksByChip = src.PhraseDryTwinTracksByChip is not null
            ? src.PhraseDryTwinTracksByChip.ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value))
            : null,
        ChipMasterVolTimeline = src.ChipMasterVolTimeline is not null
            ? new Dictionary<(int ChipIdx, int Row), byte>(src.ChipMasterVolTimeline)
            : null,
        ResidualAttenInstIds = src.ResidualAttenInstIds is not null
            ? new HashSet<int>(src.ResidualAttenInstIds)
            : null,
        State = src.State,
    };
}
