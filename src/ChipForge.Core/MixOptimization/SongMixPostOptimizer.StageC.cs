using System.Globalization;
using System.Runtime.InteropServices;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

public static partial class SongMixPostOptimizer
{
    private static unsafe (int PolishedCount, int LongGateFixedCount) RunStageC1TargetedPolish(
        MixOptimizationRequest request,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        IReadOnlyDictionary<int, CompromiseFlags> compromisedReasons,
        IReadOnlyDictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> compromiseFilterByInst,
        IReadOnlyDictionary<int, int> instToTrack,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        int multispeed,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        if (compromisedReasons.Count == 0 || string.IsNullOrWhiteSpace(request.SoundFontPath))
            return (0, 0);

        uint iterations = request.Effort switch
        {
            MixOptimizationEffort.Fast => 28u,
            MixOptimizationEffort.Standard => 64u,
            _ => 96u,
        };

        var searchOpts = SearchOptionsPresets.Get(
            request.Effort == MixOptimizationEffort.Thorough ? AutotuneEffort.Normal : AutotuneEffort.Fast).Options;
        searchOpts.EnableGreenfield = 0;
        searchOpts.EnableAnalyticalSeeds = 0;
        searchOpts.Restarts = request.Effort == MixOptimizationEffort.Fast ? (byte)1 : (byte)2;
        searchOpts.Population = request.Effort == MixOptimizationEffort.Fast ? (byte)4 : (byte)8;
        searchOpts.EnableCoordPolish = 1;

        int polishedCount = 0;
        int longGateFixedCount = 0;

        var c1Targets = compromisedReasons
            .Where(kv => kv.Value != CompromiseFlags.None && kv.Key >= 1 && kv.Key <= instruments.Count)
            .OrderBy(kv => kv.Key)
            .ToList();

        for (int c1Idx = 0; c1Idx < c1Targets.Count; c1Idx++)
        {
            var (instId, flags) = c1Targets[c1Idx];
            ct.ThrowIfCancellationRequested();
            if (!instToTrack.TryGetValue(instId, out int trk) || !analysisByTrack.TryGetValue(trk, out var analysis))
                continue;

            var inst = instruments[instId - 1];
            int pct = 48 + (int)Math.Round(23.0 * c1Idx / Math.Max(1, c1Targets.Count));
            progress?.Report(new MixOptimizationProgress(pct, "Stage C1", $"Patch {c1Idx + 1}/{c1Targets.Count}: {inst.Name}"));

            if (TryPolishCompromisedInstrument(
                request,
                analysis,
                trk,
                instId,
                inst,
                flags,
                compromiseFilterByInst,
                instToChip,
                eventInstMap,
                chipAffinityMap,
                sections,
                tables,
                emitter,
                chipModels,
                multispeed,
                sampleRate,
                iterations,
                searchOpts,
                probeCache,
                out bool hasLongGateProbe))
            {
                modifiedInstIds.Add(instId);
                polishedCount++;
                if (hasLongGateProbe)
                    longGateFixedCount++;
            }
        }

        return (polishedCount, longGateFixedCount);
    }

    private static unsafe bool TryPolishCompromisedInstrument(
        MixOptimizationRequest request,
        TrackAmbitusAnalysis analysis,
        int trk,
        int instId,
        InstrumentDef inst,
        CompromiseFlags flags,
        IReadOnlyDictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> compromiseFilterByInst,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        int multispeed,
        uint sampleRate,
        uint iterations,
        NativeSearchOptions searchOpts,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        out bool hasLongGateProbe)
    {
        hasLongGateProbe = false;
        int chipIdx = instToChip.TryGetValue(instId, out int mappedChip)
            ? mappedChip
            : ResolveInstrumentChip(instId, request.ActiveCleanEvents, eventInstMap, instToChip, chipAffinityMap, sections);

        var (seedGenome, seedFilter, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
        if ((flags & CompromiseFlags.DryTwin) != 0)
        {
            seedFilter = default;
        }
        else if ((flags & CompromiseFlags.FilterCompromise) != 0
            && compromiseFilterByInst.TryGetValue(instId, out var compInfo))
        {
            // H3: Optimize FilterCompromise patch under the chip's EXACT compromise FilterSpec from dec.ChipFilters!
            chipIdx = compInfo.ChipIdx;
            seedFilter = compInfo.CompromiseFilter;
        }

        bool is6581 = chipModels[Math.Clamp(chipIdx, 0, chipModels.Length - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
        byte chipFlag = is6581 ? (byte)1 : (byte)0;

        var (refWavs, samples) = BuildStageC1ReferenceProbes(
            request.SoundFontPath!, analysis, flags, sampleRate, probeCache, ref seedGenome, out hasLongGateProbe);
        if (refWavs.Count == 0)
            return false;

        var instSearchOpts = searchOpts;
        if (hasLongGateProbe)
        {
            // Allow analytical SF2 envelope seeding when a short-gate cell must be verified on sustained gates
            // so the optimizer derives physically matching ADSR directly from the SF2 audio reference.
            instSearchOpts.EnableAnalyticalSeeds = 1;
            instSearchOpts.Restarts = Math.Max((byte)2, instSearchOpts.Restarts);
        }

        var sampleArr = samples.ToArray();
        using var batch = new NativeDsp.PinnedWaveBatch(refWavs);
        fixed (float** ppWavs = batch.Ptrs)
        fixed (nuint* pLens = batch.Lens)
        fixed (NativeNoteSample* pSamples = sampleArr)
        {
            int rc = NativeDsp.chipforge_optimize_instrument_ex(
                ppWavs,
                pLens,
                pSamples,
                (nuint)batch.Count,
                in seedGenome,
                in seedFilter,
                iterations,
                0x51D0_0001uL ^ (uint)(instId * 7919 + trk * 101),
                1,
                sampleRate,
                chipFlag,
                multispeed,
                (float)request.Brightness,
                out var bestGenome,
                out float initLoss,
                out float bestLoss,
                in instSearchOpts);

            if (rc != 0 || !float.IsFinite(bestLoss) || bestLoss >= initLoss - 1e-4f)
                return false;

            NativeFilterSpec instFilter = (flags & (CompromiseFlags.DryTwin | CompromiseFlags.FilterCompromise)) != 0
                ? default
                : seedFilter;
            if (!CanFitGenomeAndFilter(tables, in bestGenome, in instFilter))
                return false;

            ApplyGenomeUpdateToInstrument(inst, tables, emitter, in bestGenome, in instFilter, is6581, analysis.MedianPitch);
            return true;
        }
    }

    private static (List<float[]> RefWavs, List<NativeNoteSample> Samples) BuildStageC1ReferenceProbes(
        string soundFontPath,
        TrackAmbitusAnalysis analysis,
        CompromiseFlags flags,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        ref NativeSidGenome seedGenome,
        out bool hasLongGateProbe)
    {
        // Build probes across [MinPitch, MedianPitch, MaxPitch] at real velocity + optional long-gate tail probe.
        var distinctPitches = new List<int>(4) { analysis.MinPitch, analysis.MedianPitch, analysis.MaxPitch }.Distinct().ToList();
        var refWavs = new List<float[]>(distinctPitches.Count + 1);
        var samples = new List<NativeNoteSample>(distinctPitches.Count + 1);

        float baseGate = (float)Math.Clamp(analysis.MedianGateSec, 0.12, 1.50);
        int vel = Math.Clamp(analysis.MedianVelocity, 1, 127);
        // MedianDyn already reflects MIDI velocity + CC7 + CC11; avoid double-multiplying by (vel / 127).
        float velDyn = (float)Math.Clamp(analysis.MedianDyn, 0.20, 1.0);

        foreach (int pitch in distinctPitches)
        {
            float[] wav = RenderSf2Cached(soundFontPath, analysis.DominantProgram, pitch, baseGate, vel, false, sampleRate, probeCache);
            if (wav.Length > 0)
            {
                refWavs.Add(wav);
                samples.Add(new NativeNoteSample { MidiPitch = pitch, GateSec = baseGate, VelocityDyn = velDyn });
            }
        }

        // Duration-Overrun Guard: explicit long-gate probe at TargetMaxGateSec
        hasLongGateProbe = (flags & CompromiseFlags.LongGateOverrun) != 0 && analysis.TargetMaxGateSec > 0.4;
        if (hasLongGateProbe)
        {
            float longGate = (float)Math.Clamp(analysis.TargetMaxGateSec, 0.5, 3.5);
            float[] longWav = RenderSf2Cached(soundFontPath, analysis.DominantProgram, analysis.MedianPitch, longGate, vel, false, sampleRate, probeCache);
            if (longWav.Length > 0)
            {
                refWavs.Add(longWav);
                samples.Add(new NativeNoteSample { MidiPitch = analysis.MedianPitch, GateSec = longGate, VelocityDyn = velDyn });
                seedGenome.MaxGateSec = longGate;
            }
        }

        return (refWavs, samples);
    }

    private static int RunStageC2PolyphonicCoRefinement(
        MixOptimizationRequest request,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyDictionary<int, CompromiseFlags> compromisedReasons,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        Dictionary<int, Dictionary<int, int>> sectionFtPtrsByChip,
        Dictionary<int, int> sectionFtPtrs,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        bool filterAllowed,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.SoundFontPath) || phrases.Count == 0)
            return 0;

        var selectedPhrases = SelectPolyphonicPhrases(phrases, request.Effort);
        if (selectedPhrases.Count == 0)
            return 0;

        var dryTwinIdSet = new HashSet<int>(dryTwinMap.Values.Select(v => v.DryInstId));
        var instPhrases = BuildInstrumentPhraseMap(
            phrases,
            eventInstMap,
            instruments,
            dryTwinMap,
            request.BaselineAutotuneResult?.PercInstMap,
            request.BaselineAutotuneResult?.DryTwinMap);

        int refinedPhrases = 0;

        for (int phIdx = 0; phIdx < selectedPhrases.Count; phIdx++)
        {
            var phrase = selectedPhrases[phIdx];
            ct.ThrowIfCancellationRequested();
            int pct = 72 + (int)Math.Round(15.0 * phIdx / Math.Max(1, selectedPhrases.Count));
            progress?.Report(new MixOptimizationProgress(pct, "Stage C2", $"Polyphonic phrase {phIdx + 1}/{selectedPhrases.Count} ({phrase.ActiveTrackIndices.Count} tracks)"));
            if (phrase.Index < 0 || phrase.Index >= trellis.PhraseDecisions.Count)
                continue;
            var dec = trellis.PhraseDecisions[phrase.Index];

            var chipPlacements = CollectPhraseChipPlacements(phrase, dec, eventInstMap, instruments, chipModels.Length);
            bool phraseImproved = false;

            foreach (var (chipIdx, placements) in chipPlacements)
            {
                int distinctTracksOnChip = placements.Select(p => p.TrackIndex).Distinct().Count();
                if (distinctTracksOnChip < 2 && placements.Count < 2)
                    continue;

                bool is6581 = DualSid.Is6581(chipModels[Math.Clamp(chipIdx, 0, chipModels.Length - 1)]);
                byte chipFlag = is6581 ? (byte)1 : (byte)0;
                byte chipMasterVol = dec.ChipMasterVols.GetValueOrDefault(chipIdx, (byte)15);
                var cf = dec.ChipFilters.TryGetValue(chipIdx, out var chipFDec)
                    ? chipFDec
                    : new ChipFilterDecision(ChipFilterPolicy.Bypass, null, default, []);
                var chipFilter = cf.Policy != ChipFilterPolicy.Bypass ? cf.FilterSpec : default;

                var (voices, trackRefScaled) = BuildPolyVoicesForChip(
                    request.SoundFontPath, phrase, placements, cf, chipFilter,
                    compromisedReasons, dryTwinMap, dryTwinIdSet, instruments, tables,
                    multispeed, sampleRate, probeCache, distinctTracksOnChip);
                if (voices.Count < 2 || trackRefScaled.Count == 0)
                    continue;

                var polyRefMix = SumScaledTrackReferences(trackRefScaled);
                double sumVoiceProm = voices.Sum(v => v.Prominence);
                bool isBypassSynthesis = cf.Policy == ChipFilterPolicy.Bypass && chipFilter.FiltEnabled == 0;

                double curObjective = EvaluateChipPolyphonicObjective(
                    in chipFilter, voices, trackRefScaled, polyRefMix, sumVoiceProm,
                    isBypassSynthesis, chipMasterVol, sampleRate, is6581, chipFlag, multispeed, (float)request.Brightness);

                if (filterAllowed && TryRefineChipFilterForPhrase(
                    phrase, phrases, trellis, dec, cf, chipIdx, voices, trackRefScaled, polyRefMix, sumVoiceProm,
                    isBypassSynthesis, chipMasterVol, is6581, chipFlag, request, instruments, tables, emitter,
                    dryTwinMap, instToTrack, instToChip, eventInstMap, instPhrases,
                    sectionFtPtrsByChip, sectionFtPtrs, chipModels, multispeed, secPerRow, sampleRate, probeCache, modifiedInstIds,
                    ref chipFilter, ref curObjective))
                {
                    phraseImproved = true;
                }

                if (TryRefineJointVoicePatchesForChip(
                    phrase, phrases, trellis, chipIdx, in chipFilter, voices, trackRefScaled, polyRefMix, sumVoiceProm,
                    isBypassSynthesis, chipMasterVol, is6581, chipFlag, request, instruments, tables, emitter,
                    dryTwinMap, instToTrack, instToChip, eventInstMap, instPhrases, chipModels,
                    multispeed, secPerRow, sampleRate, probeCache, modifiedInstIds, ref curObjective))
                {
                    phraseImproved = true;
                }
            }

            if (phraseImproved)
                refinedPhrases++;
        }

        EmitStageC2FilterBypasses(phrases, trellis, sectionFtPtrsByChip, sectionFtPtrs, tables, emitter, chipModels.Length);
        _ = chipAffinityMap;
        return refinedPhrases;
    }

    private static List<MusicalPhrase> SelectPolyphonicPhrases(IReadOnlyList<MusicalPhrase> phrases, MixOptimizationEffort effort)
    {
        int maxPhrases = effort switch
        {
            MixOptimizationEffort.Fast => 4,
            MixOptimizationEffort.Standard => 8,
            _ => 12,
        };

        // Pick up to 2 excerpts per unique active-track signature, prioritizing dense polyphonic phrases.
        var bySigCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var selectedPhrases = new List<MusicalPhrase>();

        foreach (var ph in phrases
            .Where(p => p.ActiveTrackIndices.Count >= 2)
            .OrderByDescending(p => p.ActiveTrackIndices.Count)
            .ThenByDescending(p => p.Events.Count))
        {
            string sig = string.Join(",", ph.ActiveTrackIndices);
            int seen = bySigCount.GetValueOrDefault(sig, 0);
            if (seen >= 2)
                continue;
            bySigCount[sig] = seen + 1;
            selectedPhrases.Add(ph);
            if (selectedPhrases.Count >= maxPhrases)
                break;
        }

        return selectedPhrases;
    }

    private static Dictionary<int, List<(int TrackIndex, int InstId, byte LayerVol, int LayerIndex)>> CollectPhraseChipPlacements(
        MusicalPhrase phrase,
        ArrangementPhraseDecision dec,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyList<InstrumentDef> instruments,
        int numSids)
    {
        // C5: Collect ALL layer voices (Layer 0 + ExtraLayers SL1/SL2) on their actual target chips.
        var chipPlacements = new Dictionary<int, List<(int TrackIndex, int InstId, byte LayerVol, int LayerIndex)>>();
        foreach (int trk in phrase.ActiveTrackIndices)
        {
            var repEv = phrase.Events.FirstOrDefault(e => e.Trk == trk && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                ?? phrase.Events.FirstOrDefault(e => e.Trk == trk);
            if (repEv is null || !eventInstMap.TryGetValue(repEv.Id, out int instId) || instId < 1 || instId > instruments.Count)
                continue;

            var inst = instruments[instId - 1];
            int[] layerChips = dec.TrackLayerChips.TryGetValue(trk, out var lc) && lc.Length > 0
                ? lc
                : [dec.TrackPrimaryChips.GetValueOrDefault(trk, 0)];

            int chip0 = Math.Clamp(layerChips[0], 0, numSids - 1);
            if (!chipPlacements.TryGetValue(chip0, out var list0))
            {
                list0 = [];
                chipPlacements[chip0] = list0;
            }
            list0.Add((trk, instId, Math.Clamp(inst.PrimaryLayerVol, (byte)1, (byte)15), 0));

            if (inst.ExtraLayers is { Count: > 0 } extraLayers)
            {
                for (int ei = 0; ei < extraLayers.Count; ei++)
                {
                    var spec = extraLayers[ei];
                    if (spec.InstId < 1 || spec.InstId > instruments.Count)
                        continue;
                    int targetChip = (ei + 1) < layerChips.Length
                        ? Math.Clamp(layerChips[ei + 1], 0, numSids - 1)
                        : (spec.CrossChip ? (chip0 + Math.Max(1, spec.TargetChipOffset)) % numSids : chip0);

                    if (!chipPlacements.TryGetValue(targetChip, out var listSub))
                    {
                        listSub = [];
                        chipPlacements[targetChip] = listSub;
                    }
                    byte sVol = Math.Clamp(spec.LayerVol > 0 ? spec.LayerVol : instruments[spec.InstId - 1].PrimaryLayerVol, (byte)1, (byte)15);
                    listSub.Add((trk, spec.InstId, sVol, ei + 1));
                }
            }
        }
        return chipPlacements;
    }

    private static (List<PolyVoiceState> Voices, Dictionary<int, float[]> TrackRefScaled) BuildPolyVoicesForChip(
        string soundFontPath,
        MusicalPhrase phrase,
        List<(int TrackIndex, int InstId, byte LayerVol, int LayerIndex)> placements,
        ChipFilterDecision cf,
        NativeFilterSpec chipFilter,
        IReadOnlyDictionary<int, CompromiseFlags> compromisedReasons,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        HashSet<int> dryTwinIdSet,
        IReadOnlyList<InstrumentDef> instruments,
        SongTables tables,
        int multispeed,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        int distinctTracksOnChip)
    {
        var voices = new List<PolyVoiceState>(placements.Count);
        var trackRefScaled = new Dictionary<int, float[]>();

        foreach (var (trk, rawInstId, layerVol, layerIdx) in placements)
        {
            var stats = phrase.TrackAmbitus[trk];
            int effInstId = rawInstId;
            if (layerIdx == 0
                && cf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                && cf.DryTwinTrackIndices.Contains(trk)
                && dryTwinMap.TryGetValue(rawInstId, out var dtFb)
                && dtFb.DryInstId >= 1 && dtFb.DryInstId <= instruments.Count)
            {
                effInstId = dtFb.DryInstId;
            }

            var inst = instruments[effInstId - 1];
            var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
            float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
            int vel = Math.Clamp(stats.MedianVel, 1, 127);
            float dyn = (float)Math.Clamp(stats.MedianDyn, 0.20, 1.0);
            float[] refWav = RenderSf2Cached(
                soundFontPath, stats.DominantProgram, stats.MedianPitch, gate, vel, stats.IsLegatoDominant, sampleRate, probeCache);
            if (refWav.Length == 0)
                continue;

            if (!trackRefScaled.ContainsKey(trk))
            {
                // Prefer unnormalized SF2 probe (true preset gain + Vel/CC7/CC11) for polyphonic mix balance;
                // fall back to normalized probe scaled by CC7/CC11 only when raw SF2 is unavailable.
                float[] rawMixRef = NativeDsp.RenderSf2ProbeRaw(
                    soundFontPath,
                    [stats.DominantProgram],
                    stats.MedianPitch,
                    gate,
                    gate + 0.25f,
                    sampleRate,
                    isPerc: false,
                    vel,
                    stats.MedianCc7,
                    stats.MedianCc11);
                if (rawMixRef.Length > 0)
                {
                    trackRefScaled[trk] = rawMixRef;
                }
                else
                {
                    float fallbackGain = (float)Math.Clamp((stats.MedianCc7 / 127.0) * (stats.MedianCc11 / 127.0), 0.10, 1.0);
                    var scaled = new float[refWav.Length];
                    for (int i = 0; i < refWav.Length; i++)
                        scaled[i] = refWav[i] * fallbackGain;
                    trackRefScaled[trk] = scaled;
                }
            }

            bool isExplicitDry = FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(
                effInstId, inst, origInstFp: null, dryTwinIds: dryTwinIdSet);
            bool isCompromisedFilt = (compromisedReasons.GetValueOrDefault(effInstId) & CompromiseFlags.FilterCompromise) != 0;
            bool usesChipFilter = cf.Policy switch
            {
                ChipFilterPolicy.Bypass => !isExplicitDry && chipFilter.FiltEnabled != 0,
                ChipFilterPolicy.SharedCompromise => !isExplicitDry
                    && (inst.IsPerNoteFilter || isCompromisedFilt || chipFilter.FiltEnabled != 0),
                _ => !isExplicitDry && cf.OwnerTrackIndex == trk,
            };

            voices.Add(new PolyVoiceState
            {
                TrackIndex = trk,
                InstId = effInstId,
                Inst = inst,
                LayerIndex = layerIdx,
                IsExplicitDry = isExplicitDry,
                Stats = stats,
                Genome = g,
                Filter = f,
                RefWav = refWav,
                Sample = new NativeNoteSample { MidiPitch = stats.MedianPitch, GateSec = gate, VelocityDyn = dyn },
                Prominence = Math.Max(0.05, phrase.TrackProminence.GetValueOrDefault(trk, 1.0 / Math.Max(1, distinctTracksOnChip))),
                LayerVol = layerVol,
                UsesChipFilter = usesChipFilter,
                IsSharedCompromiseVoice = isCompromisedFilt,
            });
        }

        return (voices, trackRefScaled);
    }

    private static float[] SumScaledTrackReferences(Dictionary<int, float[]> trackRefScaled)
    {
        // C5: Sum SF2 references at their true SF2 loudness (no TrackProminence multiplication/double-counting).
        int maxMixLen = trackRefScaled.Values.Max(w => w.Length);
        var polyRefMix = new float[maxMixLen];
        foreach (var trkRef in trackRefScaled.Values)
        {
            for (int i = 0; i < trkRef.Length; i++)
                polyRefMix[i] += trkRef[i];
        }
        return polyRefMix;
    }

    private static double EvaluateChipPolyphonicObjective(
        in NativeFilterSpec testFilter,
        List<PolyVoiceState> voices,
        Dictionary<int, float[]> trackRefScaled,
        float[] polyRefMix,
        double sumVoiceProm,
        bool isBypassSynthesis,
        byte chipMasterVol,
        uint sampleRate,
        bool is6581,
        byte chipFlag,
        int multispeed,
        float brightness)
    {
        double voiceLossWeighted = 0.0;
        var renderedVoices = new List<float[]>(voices.Count);
        foreach (var v in voices)
        {
            // C5: Apply active testFilter to EVERY voice routed through the chip filter (including SharedCompromise).
            bool voiceUsesTestFilter = testFilter.FiltEnabled != 0
                && !v.IsExplicitDry
                && (isBypassSynthesis || v.UsesChipFilter);
            // Single-voice native synthesis emulates voice 0 (bit 0x01); remap active voice bit for DSP parity.
            var appliedFilt = voiceUsesTestFilter
                ? testFilter with { FiltVoiceMask = (byte)(testFilter.FiltVoiceMask | 0x01) }
                : (v.Filter.FiltEnabled != 0 && !v.IsExplicitDry
                    ? v.Filter with { FiltVoiceMask = (byte)(v.Filter.FiltVoiceMask | 0x01) }
                    : v.Filter);
            float singleLoss = NativeDsp.EvalGenomeLoss(
                [v.RefWav],
                [v.Sample],
                in v.Genome,
                in appliedFilt,
                sampleRate,
                is6581,
                multispeed,
                voicesMode: 1,
                brightness: brightness);
            voiceLossWeighted += (v.Prominence / Math.Max(1e-6, sumVoiceProm)) * singleLoss;

            float[] synth = SynthesizeVoiceMono(
                in v.Genome, in appliedFilt, v.Sample.MidiPitch, v.Sample.GateSec, v.Sample.VelocityDyn,
                sampleRate, chipFlag, multispeed, v.LayerVol);
            renderedVoices.Add(synth);
        }

        double polyLoss = ComputePolyphonicMixLoss(
            polyRefMix, renderedVoices, voices, trackRefScaled, chipMasterVol, sampleRate, is6581);
        return 0.55 * polyLoss + 0.45 * voiceLossWeighted;
    }

    private static bool TryRefineChipFilterForPhrase(
        MusicalPhrase phrase,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        ArrangementPhraseDecision dec,
        ChipFilterDecision cf,
        int chipIdx,
        List<PolyVoiceState> voices,
        Dictionary<int, float[]> trackRefScaled,
        float[] polyRefMix,
        double sumVoiceProm,
        bool isBypassSynthesis,
        byte chipMasterVol,
        bool is6581,
        byte chipFlag,
        MixOptimizationRequest request,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, HashSet<int>> instPhrases,
        Dictionary<int, Dictionary<int, int>> sectionFtPtrsByChip,
        Dictionary<int, int> sectionFtPtrs,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        ref NativeFilterSpec chipFilter,
        ref double curObjective)
    {
        bool hasNonDryVoice = voices.Any(v => !v.IsExplicitDry);
        if (!hasNonDryVoice || (chipFilter.FiltEnabled == 0 && !isBypassSynthesis))
            return false;

        var filteredChipVoices = isBypassSynthesis
            ? voices.Where(v => !v.IsExplicitDry).ToList()
            : voices.Where(v => v.UsesChipFilter).ToList();
        if (filteredChipVoices.Count == 0)
            return false;

        var filterCandidates = isBypassSynthesis
            ? BuildPolyLpSectionFilterNeighborhood(is6581)
            : BuildFilterNeighborhood(chipFilter, is6581);
        var topCandidates = RankFilterNeighborhoodViaNativeGrid(
            filteredChipVoices,
            filterCandidates,
            sampleRate,
            chipFlag,
            multispeed,
            (float)request.Brightness,
            maxKeep: isBypassSynthesis ? 8 : 6);

        double bestObjective = curObjective;
        var bestFilter = chipFilter;
        foreach (var candF in topCandidates)
        {
            double score = EvaluateChipPolyphonicObjective(
                in candF, voices, trackRefScaled, polyRefMix, sumVoiceProm,
                isBypassSynthesis, chipMasterVol, sampleRate, is6581, chipFlag, multispeed, (float)request.Brightness);
            if (score < bestObjective)
            {
                bestObjective = score;
                bestFilter = candF;
            }
        }

        double minGain = isBypassSynthesis ? 0.004 : 1e-4;
        if (curObjective - bestObjective < minGain || !CanFitFilterRows(tables, in bestFilter))
            return false;

        if (cf.Policy == ChipFilterPolicy.SharedCompromise || isBypassSynthesis)
        {
            int newFtPtr = emitter.AppendFilterProgram(tables, in bestFilter, is6581);
            if (newFtPtr <= 0)
                return false;
            sectionFtPtrsByChip[chipIdx][phrase.Index] = newFtPtr;
            if (chipIdx == 0)
                sectionFtPtrs[phrase.Index] = newFtPtr;
            chipFilter = bestFilter;
            curObjective = bestObjective;
            return true;
        }

        if (cf.OwnerTrackIndex is not { } ownerTrk)
            return false;

        int? emittedFtPtr = null;
        bool anyOwnerMutated = false;
        foreach (var ov in voices)
        {
            if (ov.TrackIndex != ownerTrk || ov.IsSharedCompromiseVoice || ov.IsExplicitDry || !ov.UsesChipFilter)
                continue;

            bool canMutate = TryPrepareMutableInstrumentForPhrase(
                ov,
                chipIdx,
                phrase,
                phrases,
                trellis,
                voices,
                in ov.Genome,
                in ov.Filter,
                in ov.Genome,
                in bestFilter,
                curObjective - bestObjective,
                request,
                instruments,
                dryTwinMap,
                instToTrack,
                instToChip,
                eventInstMap,
                instPhrases,
                chipModels,
                multispeed,
                secPerRow,
                sampleRate,
                probeCache);
            if (!canMutate)
                continue;

            emittedFtPtr ??= emitter.AppendFilterProgram(tables, in bestFilter, is6581);
            if (emittedFtPtr > 0)
            {
                ov.Filter = bestFilter;
                ov.Inst.FtPtr = emittedFtPtr.Value;
                modifiedInstIds.Add(ov.InstId);
                anyOwnerMutated = true;
            }
        }

        if (!anyOwnerMutated)
            return false;

        chipFilter = bestFilter;
        curObjective = bestObjective;
        _ = dec;
        return true;
    }

    private static bool TryRefineJointVoicePatchesForChip(
        MusicalPhrase phrase,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        int chipIdx,
        in NativeFilterSpec chipFilter,
        List<PolyVoiceState> voices,
        Dictionary<int, float[]> trackRefScaled,
        float[] polyRefMix,
        double sumVoiceProm,
        bool isBypassSynthesis,
        byte chipMasterVol,
        bool is6581,
        byte chipFlag,
        MixOptimizationRequest request,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, HashSet<int>> instPhrases,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        ref double curObjective)
    {
        bool anyImproved = false;
        var leadVoice = voices.OrderByDescending(v => v.Stats.IsMelodyRole ? 1 : 0).ThenByDescending(v => v.Prominence).First();

        foreach (var v in voices)
        {
            var origGenome = v.Genome;
            var bestVoiceGenome = origGenome;
            double bestMoveObj = curObjective;

            bool isLead = v.TrackIndex == leadVoice.TrackIndex;
            var candidateGenomes = BuildJointPatchMoves(in origGenome, in leadVoice.Genome, v.Stats.IsBassRole, v.Sample.GateSec, isLeadVoice: isLead);
            foreach (var candG in candidateGenomes)
            {
                v.Genome = candG;
                double moveObj = EvaluateChipPolyphonicObjective(
                    in chipFilter, voices, trackRefScaled, polyRefMix, sumVoiceProm,
                    isBypassSynthesis, chipMasterVol, sampleRate, is6581, chipFlag, multispeed, (float)request.Brightness);
                if (moveObj < bestMoveObj - 1e-4)
                {
                    bestMoveObj = moveObj;
                    bestVoiceGenome = candG;
                }
            }

            if (bestMoveObj >= curObjective - 1e-4)
            {
                v.Genome = origGenome;
                continue;
            }

            // Preserve SharedCompromise IsPerNoteFilter=false / FtPtr=0 invariant on write-back.
            var appliedF = v.IsSharedCompromiseVoice
                ? default
                : ((v.Inst.IsPerNoteFilter && chipFilter.FiltEnabled != 0) ? chipFilter : v.Filter);
            if (CanFitGenomeAndFilter(tables, in bestVoiceGenome, in appliedF)
                && TryPrepareMutableInstrumentForPhrase(
                    v,
                    chipIdx,
                    phrase,
                    phrases,
                    trellis,
                    voices,
                    in origGenome,
                    in v.Filter,
                    in bestVoiceGenome,
                    in appliedF,
                    curObjective - bestMoveObj,
                    request,
                    instruments,
                    dryTwinMap,
                    instToTrack,
                    instToChip,
                    eventInstMap,
                    instPhrases,
                    chipModels,
                    multispeed,
                    secPerRow,
                    sampleRate,
                    probeCache))
            {
                v.Genome = bestVoiceGenome;
                v.Filter = appliedF;
                ApplyGenomeUpdateToInstrument(v.Inst, tables, emitter, in bestVoiceGenome, in appliedF, is6581, v.Stats.MedianPitch);
                modifiedInstIds.Add(v.InstId);
                curObjective = bestMoveObj;
                anyImproved = true;
            }
            else
            {
                v.Genome = origGenome;
            }
        }

        return anyImproved;
    }

    private static void EmitStageC2FilterBypasses(
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        Dictionary<int, Dictionary<int, int>> sectionFtPtrsByChip,
        Dictionary<int, int> sectionFtPtrs,
        SongTables tables,
        TableEmitter emitter,
        int numSids)
    {
        // Ensure any chip that gained its first section filter in Stage C2 emits explicit 0x90 0x00 bypass
        // for unfiltered phrases so $D417 never leaks across phrase boundaries.
        for (int c = 0; c < numSids; c++)
        {
            if (!sectionFtPtrsByChip.TryGetValue(c, out var chipFtMap)
                || chipFtMap.Count == 0
                || chipFtMap.Count >= phrases.Count)
            {
                continue;
            }
            int bypassPtr = emitter.AppendFilterBypass(tables);
            if (bypassPtr <= 0)
                continue;
            for (int pIdx = 0; pIdx < phrases.Count; pIdx++)
            {
                if (chipFtMap.ContainsKey(pIdx))
                    continue;

                // Never overwrite ExclusiveOwner/SharedCompromise phrases with bypassPtr; only backfill explicit Bypass phrases.
                bool shouldBypass = pIdx >= trellis.PhraseDecisions.Count
                    || !trellis.PhraseDecisions[pIdx].ChipFilters.TryGetValue(c, out var cfPol)
                    || cfPol.Policy == ChipFilterPolicy.Bypass;
                if (!shouldBypass)
                    continue;
                chipFtMap[pIdx] = bypassPtr;
                if (c == 0)
                    sectionFtPtrs[pIdx] = bypassPtr;
            }
        }
    }

    /// <summary>
    /// Step 2e: Searches for descending per-note filter attack sweeps (~40-140 ms) on
    /// harmonically rich instruments that gained exclusive single-voice $D417 filter ownership
    /// in at least one phrase, adopting only on clear loss improvement (&gt;= 0.004).
    /// </summary>
    private static unsafe void RunStageC3PerNoteFilterSweeps(
        MixOptimizationRequest request,
        List<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        Dictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        List<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        int multispeed,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        HashSet<int> modifiedInstIds,
        IProgress<MixOptimizationProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.SoundFontPath) || !File.Exists(request.SoundFontPath))
            return;

        var c3Targets = CollectExclusiveFilterSweepTargets(phrases, trellis, analysisByTrack, dryTwinMap, instToTrack, instruments);
        for (int c3Idx = 0; c3Idx < c3Targets.Count; c3Idx++)
        {
            var (instId, analysis) = c3Targets[c3Idx];
            ct.ThrowIfCancellationRequested();
            var inst = instruments[instId - 1];
            int pct = 88 + (int)Math.Round(5.0 * c3Idx / Math.Max(1, c3Targets.Count));
            progress?.Report(new MixOptimizationProgress(pct, "Stage C3", $"Filter sweep {c3Idx + 1}/{c3Targets.Count}: {inst.Name}"));

            if (TryApplyPerNoteFilterSweep(
                request, instId, inst, analysis, dryTwinMap, instToTrack, instToChip, eventInstMap,
                chipAffinityMap, sections, instruments, tables, emitter, chipModels, multispeed, sampleRate, probeCache))
            {
                modifiedInstIds.Add(instId);
            }
        }
    }

    private static List<(int InstId, TrackAmbitusAnalysis Analysis)> CollectExclusiveFilterSweepTargets(
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, int> instToTrack,
        IReadOnlyList<InstrumentDef> instruments)
    {
        var dryTwinIds = new HashSet<int>(dryTwinMap.Values.Select(v => v.DryInstId));
        var exclusiveFilterTracks = new HashSet<int>();

        for (int pIdx = 0; pIdx < phrases.Count && pIdx < trellis.PhraseDecisions.Count; pIdx++)
        {
            var dec = trellis.PhraseDecisions[pIdx];
            foreach (var cf in dec.ChipFilters.Values)
            {
                if (cf.Policy is ChipFilterPolicy.ExclusiveOwnerPlusDryTwins or ChipFilterPolicy.ExclusiveOwner
                    && cf.OwnerTrackIndex is { } ownerTrk)
                {
                    exclusiveFilterTracks.Add(ownerTrk);
                }
            }
        }

        var c3Targets = new List<(int InstId, TrackAmbitusAnalysis Analysis)>();
        if (exclusiveFilterTracks.Count == 0)
            return c3Targets;

        for (int instId = 1; instId <= instruments.Count; instId++)
        {
            var inst = instruments[instId - 1];
            if (inst.IsPerNoteFilter || inst.IsSongLocalCombo || inst.IsChord || inst.IsAutotunedPerc || dryTwinIds.Contains(instId))
                continue;
            if (!instToTrack.TryGetValue(instId, out int trk) || !exclusiveFilterTracks.Contains(trk))
                continue;
            if (!analysisByTrack.TryGetValue(trk, out var analysis))
                continue;
            c3Targets.Add((instId, analysis));
        }

        return c3Targets;
    }

    private static unsafe bool TryApplyPerNoteFilterSweep(
        MixOptimizationRequest request,
        int instId,
        InstrumentDef inst,
        TrackAmbitusAnalysis analysis,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        int multispeed,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache)
    {
        int chipIdx = instToChip.TryGetValue(instId, out int mappedChip)
            ? mappedChip
            : ResolveInstrumentChip(instId, request.ActiveCleanEvents, eventInstMap, instToChip, chipAffinityMap, sections);
        bool is6581 = chipModels[Math.Clamp(chipIdx, 0, chipModels.Length - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
        byte chipFlag = is6581 ? (byte)1 : (byte)0;

        var (genome, curFilter, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
        byte steadyWave = genome.WtLen > 0 ? genome.WtWave[0] : genome.FirstWave;
        if ((steadyWave & 0x60) == 0 || genome.HasVib != 0 || curFilter.FiltEnvTicks > 0)
            return false;

        // Pre-allocation hardware-neutral mask; Stage3Fx.FilterSovereignty narrows to exact physical 1 << lc post-allocation.
        const byte activeMask = 0x07;

        var distinctPitches = new[] { analysis.MinPitch, analysis.MedianPitch, analysis.MaxPitch }.Distinct().ToList();
        float baseGate = (float)Math.Clamp(analysis.MedianGateSec, 0.12, 1.50);
        int vel = Math.Clamp(analysis.MedianVelocity, 1, 127);
        // MedianDyn already encodes velocity + CC7 + CC11; avoid double-multiplying.
        float velDyn = (float)Math.Clamp(analysis.MedianDyn, 0.20, 1.0);

        var refWavs = new List<float[]>(distinctPitches.Count);
        var samples = new List<NativeNoteSample>(distinctPitches.Count);
        foreach (int pitch in distinctPitches)
        {
            float[] wav = RenderSf2Cached(request.SoundFontPath!, analysis.DominantProgram, pitch, baseGate, vel, false, sampleRate, probeCache);
            if (wav.Length > 0)
            {
                refWavs.Add(wav);
                samples.Add(new NativeNoteSample { MidiPitch = pitch, GateSec = baseGate, VelocityDyn = velDyn });
            }
        }
        if (refWavs.Count == 0)
            return false;

        var candidates = new List<NativeFilterSpec>(10)
        {
            curFilter.FiltEnabled != 0
                ? curFilter
                : new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = activeMask }
        };
        foreach (byte startCut in new byte[] { 0x90, 0xB8, 0xD8 })
        {
            foreach (sbyte step in new sbyte[] { -4, -8, -12 })
            {
                candidates.Add(new NativeFilterSpec
                {
                    FiltEnabled = 1,
                    FiltMode = Gt2Constants.FilterLp,
                    FiltCutoff = 0x30,
                    FiltRes = 2,
                    FiltVoiceMask = activeMask,
                    FiltEnvStart = startCut,
                    FiltEnvTicks = 12,
                    FiltEnvStep = step,
                });
            }
        }

        var sampleArr = samples.ToArray();
        var genomes = Enumerable.Repeat(genome, refWavs.Count).ToArray();
        var evalGrid = candidates
            .Select(c => c.FiltEnabled != 0 ? c with { FiltVoiceMask = activeMask } : c)
            .ToArray();
        var losses = new float[evalGrid.Length];

        using var batch = new NativeDsp.PinnedWaveBatch(refWavs);
        fixed (float** ppWavs = batch.Ptrs)
        fixed (nuint* pLens = batch.Lens)
        fixed (NativeNoteSample* pSamples = sampleArr)
        fixed (NativeSidGenome* pGenomes = genomes)
        fixed (NativeFilterSpec* pGrid = evalGrid)
        fixed (float* pLosses = losses)
        {
            int rc = NativeDsp.chipforge_eval_filter_grid(
                ppWavs,
                pLens,
                pSamples,
                (nuint)batch.Count,
                pGenomes,
                (nuint)genomes.Length,
                pGrid,
                (nuint)evalGrid.Length,
                sampleRate,
                chipFlag,
                multispeed,
                1,
                (float)request.Brightness,
                pLosses);
            if (rc != 0)
                return false;
        }

        float baseLoss = losses[0];
        int bestIdx = 0;
        float bestLoss = baseLoss;
        for (int ci = 1; ci < losses.Length; ci++)
        {
            // Mild Q-coloration regularizer matching Stage C2
            float qPen = 0.002f * Math.Max(0, candidates[ci].FiltRes - 2);
            float adjLoss = losses[ci] + qPen;
            if (adjLoss < bestLoss)
            {
                bestLoss = adjLoss;
                bestIdx = ci;
            }
        }

        if (bestIdx <= 0 || bestLoss >= baseLoss - 0.004f)
            return false;

        var bestSweep = candidates[bestIdx];
        if (!CanFitFilterRows(tables, in bestSweep))
            return false;

        int ftPtr = emitter.AppendFilterProgram(tables, in bestSweep, is6581, analysis.MedianPitch);
        if (ftPtr <= 0)
            return false;

        // Preserve a dry twin with true deprivation cost (baseLoss - bestLoss) before adding per-note filter
        // so Stage C3 never creates an un-twinned dep=1.0 filter monopoly (including previously static FtPtr > 0).
        AttachDryTwinIfNeeded(
            request, instId, inst, analysis.TrackIndex, baseLoss - bestLoss,
            dryTwinMap, instToTrack, instToChip, eventInstMap, instruments);

        inst.IsPerNoteFilter = true;
        inst.FtPtr = ftPtr;
        return true;
    }

    private static void AttachDryTwinIfNeeded(
        MixOptimizationRequest request,
        int instId,
        InstrumentDef inst,
        int trackIndex,
        float depGain,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        IReadOnlyDictionary<int, int> eventInstMap,
        List<InstrumentDef> instruments)
    {
        if (dryTwinMap.ContainsKey(instId) || inst.IsPerNoteFilter)
            return;

        var activeIds = new HashSet<int>(eventInstMap.Values);
        foreach (var kv in dryTwinMap)
        {
            activeIds.Add(kv.Key);
            activeIds.Add(kv.Value.DryInstId);
        }
        if (request.BaselineAutotuneResult?.PercInstMap is { } pMap)
            foreach (int pid in pMap.Values) activeIds.Add(pid);
        ExpandReferencedSubLayerInstIds(activeIds, instruments);
        if (activeIds.Count >= byte.MaxValue || instruments.Count >= byte.MaxValue)
            return;

        var dryClone = inst.Clone();
        dryClone.Id = instruments.Count + 1;
        dryClone.FtPtr = 0;
        dryClone.IsPerNoteFilter = false;
        dryClone.IsExplicitlyDryLayer = true;
        dryClone.AutoVariantRule = null;
        dryClone.BakedFromInstId = inst.BakedFromInstId > 0 ? inst.BakedFromInstId : inst.Id;
        instruments.Add(dryClone);
        instToTrack[dryClone.Id] = trackIndex;
        instToChip[dryClone.Id] = instToChip.GetValueOrDefault(instId, 0);
        double trueDep = Math.Clamp((double)depGain, 0.0, 4.0);
        dryTwinMap[instId] = new Stage3Fx.DryTwinFallback(dryClone.Id, trueDep);
    }

    private sealed class PolyVoiceState
    {
        public int TrackIndex { get; init; }
        public int InstId { get; set; }
        public InstrumentDef Inst { get; set; } = null!;
        public int LayerIndex { get; init; }
        public bool IsExplicitDry { get; init; }
        public TrackAmbitusStats Stats { get; init; } = null!;
        public NativeSidGenome Genome;
        public NativeFilterSpec Filter;
        public float[] RefWav { get; init; } = [];
        public NativeNoteSample Sample { get; init; }
        public double Prominence { get; init; }
        public byte LayerVol { get; init; } = 15;
        public bool UsesChipFilter { get; init; }
        public bool IsSharedCompromiseVoice { get; init; }
    }

    private static List<NativeFilterSpec> BuildPolyLpSectionFilterNeighborhood(bool is6581)
    {
        byte[] cutoffs = is6581
            ? [0x48, 0x60, 0x78, 0x90, 0xA8, 0xC0, 0xD8]
            : [0x28, 0x40, 0x58, 0x70, 0x88, 0xA0, 0xB8, 0xD0];
        byte[] resonances = [0, 2, 4];

        var list = new List<NativeFilterSpec>(cutoffs.Length * resonances.Length);
        foreach (byte cut in cutoffs)
        {
            foreach (byte res in resonances)
            {
                list.Add(new NativeFilterSpec
                {
                    FiltEnabled = 1,
                    FiltMode = Gt2Constants.FilterLp,
                    FiltCutoff = cut,
                    FiltRes = res,
                    // Pre-allocation hardware-neutral mask; Stage3Fx.FilterSovereignty strips dry/percussion channels post-allocation.
                    FiltVoiceMask = 0x07,
                });
            }
        }
        return list;
    }

    private static List<NativeFilterSpec> BuildFilterNeighborhood(NativeFilterSpec center, bool is6581)
    {
        byte floor = is6581 ? (byte)0x34 : (byte)0x04;
        int[] cutOffsets = [-16, -8, 0, 8, 16];
        int[] resOffsets = [-1, 0, 1];
        byte[] modes = [Gt2Constants.FilterLp, Gt2Constants.FilterBp, Gt2Constants.FilterHp];

        var list = new List<NativeFilterSpec>(cutOffsets.Length * resOffsets.Length + 2);
        foreach (int dc in cutOffsets)
        {
            byte cut = (byte)Math.Clamp(center.FiltCutoff + dc, floor, 255);
            foreach (int dr in resOffsets)
            {
                byte res = (byte)Math.Clamp((center.FiltRes & 0x0F) + dr, 0, 15);
                list.Add(center with
                {
                    FiltEnabled = 1,
                    FiltCutoff = cut,
                    FiltRes = (byte)((center.FiltRes & 0xF0) | res),
                    FiltVoiceMask = 0x07,
                });
            }
        }

        // Also test mode alternatives at center cutoff
        foreach (byte m in modes)
        {
            if ((center.FiltMode & 0xF0) != m)
            {
                list.Add(center with
                {
                    FiltEnabled = 1,
                    FiltMode = m,
                    FiltVoiceMask = 0x07,
                });
            }
        }
        return list;
    }

    private static unsafe List<NativeFilterSpec> RankFilterNeighborhoodViaNativeGrid(
        List<PolyVoiceState> voices,
        List<NativeFilterSpec> candidates,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        int maxKeep)
    {
        if (candidates.Count <= maxKeep || voices.Count == 0)
            return candidates;

        var refWavs = voices.Select(v => v.RefWav).ToList();
        var samples = voices.Select(v => v.Sample).ToArray();
        var genomes = voices.Select(v => v.Genome).ToArray();
        var evalGrid = candidates
            .Select(c => c.FiltEnabled != 0 ? c with { FiltVoiceMask = 0x07 } : c)
            .ToArray();
        var losses = new float[evalGrid.Length];

        using var batch = new NativeDsp.PinnedWaveBatch(refWavs);
        fixed (float** ppWavs = batch.Ptrs)
        fixed (nuint* pLens = batch.Lens)
        fixed (NativeNoteSample* pSamples = samples)
        fixed (NativeSidGenome* pGenomes = genomes)
        fixed (NativeFilterSpec* pGrid = evalGrid)
        fixed (float* pLosses = losses)
        {
            int rc = NativeDsp.chipforge_eval_filter_grid(
                ppWavs,
                pLens,
                pSamples,
                (nuint)batch.Count,
                pGenomes,
                (nuint)genomes.Length,
                pGrid,
                (nuint)evalGrid.Length,
                sampleRate,
                is6581,
                multispeed,
                1,
                brightness,
                pLosses);
            if (rc != 0)
                return candidates.Take(maxKeep).ToList();
        }

        return Enumerable.Range(0, evalGrid.Length)
            .OrderBy(i => losses[i])
            .Take(maxKeep)
            .Select(i => candidates[i])
            .ToList();
    }

    private static void ExpandReferencedSubLayerInstIds(HashSet<int> activeIds, List<InstrumentDef> instruments)
    {
        var queue = new Queue<int>(activeIds);
        while (queue.Count > 0)
        {
            int id = queue.Dequeue();
            if (id < 1 || id > instruments.Count)
                continue;
            var ins = instruments[id - 1];
            if (ins.DualLayerInstId is int dlId && dlId >= 1 && dlId <= instruments.Count && activeIds.Add(dlId))
                queue.Enqueue(dlId);
            if (ins.DrumLayerInstId is int drmId && drmId >= 1 && drmId <= instruments.Count && activeIds.Add(drmId))
                queue.Enqueue(drmId);
            if (ins.ExtraLayers is { Count: > 0 } extras)
            {
                foreach (var ex in extras)
                {
                    if (ex.InstId >= 1 && ex.InstId <= instruments.Count && activeIds.Add(ex.InstId))
                        queue.Enqueue(ex.InstId);
                }
            }
        }
    }

    internal static unsafe List<NativeSidGenome> BuildJointPatchMoves(
        in NativeSidGenome target,
        in NativeSidGenome lead,
        bool isBassRole,
        float gateSec,
        bool isLeadVoice = false)
    {
        var moves = new List<NativeSidGenome>(10);

        // 1. Sustain S +-1..2
        int curS = (target.Sr >> 4) & 0x0F;
        int curR = target.Sr & 0x0F;
        int[] sDeltas = [-2, -1, 1, 2];
        foreach (int ds in sDeltas)
        {
            int ns = Math.Clamp(curS + ds, 0, 15);
            if (ns != curS)
            {
                var g = target;
                g.Sr = (byte)((ns << 4) | curR);
                moves.Add(g);
            }
        }

        // 2. Release tightening when R >= 8 (reduces muddy tail bleed in dense polyphony)
        if (curR >= 8 && gateSec <= 0.65f)
        {
            var g = target;
            g.Sr = (byte)((curS << 4) | Math.Min(6, curR - 2));
            moves.Add(g);
        }

        if (!isLeadVoice)
        {
            byte targetWave = target.WtLen > 0 ? target.WtWave[0] : target.FirstWave;
            byte leadWave = lead.WtLen > 0 ? lead.WtWave[0] : lead.FirstWave;
            byte targetFam = (byte)(targetWave & 0xF0);
            byte leadFam = (byte)(leadWave & 0xF0);

            // 3. PW separation between Lead & Accompaniment when both use Pulse (0x40)
            if ((targetFam & 0x40) != 0 && (leadFam & 0x40) != 0)
            {
                int curPw = target.PtInit & 0x0FFF;
                int[] pwOffsets = [-0x180, 0x180];
                foreach (int dp in pwOffsets)
                {
                    int npw = Math.Clamp(curPw + dp, 0x0100, 0x0E80);
                    if (npw != curPw)
                    {
                        var g = target;
                        g.PtInit = (ushort)npw;
                        moves.Add(g);
                    }
                }
            }

            // 4. Waveform contrast if Lead & Accompaniment share identical waveform family
            if (targetFam == leadFam && target.WtLen > 0 && (targetWave & 0x80) == 0)
            {
                byte[] contrastWaves = isBassRole
                    ? [0x21, 0x41]
                    : [0x11, 0x41, 0x21];
                foreach (byte cw in contrastWaves)
                {
                    if ((cw & 0xF0) == targetFam)
                        continue;
                    var g = target;
                    g.WtWave[0] = (byte)(cw | (targetWave & 0x06));
                    if ((cw & 0x40) != 0 && g.PtInit == 0)
                        g.PtInit = 0x0600;
                    moves.Add(g);
                }
            }
        }

        return moves;
    }

    private static unsafe float[] SynthesizeVoiceMono(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        int pitch,
        float gateSec,
        float velDyn,
        uint sampleRate,
        byte is6581,
        int multispeed,
        byte layerVol)
    {
        int cap = Math.Max(2048, (int)((gateSec + 0.35f) * sampleRate));
        var buf = new float[cap];
        fixed (float* pBuf = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome_raw(
                in genome,
                in filter,
                pitch,
                gateSec,
                velDyn,
                1,
                sampleRate,
                is6581,
                multispeed,
                1,
                pBuf,
                (nuint)buf.Length,
                out _);
            int len = Math.Clamp((int)written, 0, buf.Length);
            if (len == 0)
                return [];

            float gain = Math.Clamp(layerVol, (byte)1, (byte)15) / 15.0f;
            if (Math.Abs(gain - 1.0f) > 1e-4f)
            {
                for (int i = 0; i < len; i++)
                    buf[i] *= gain;
            }
            return len == buf.Length ? buf : buf[..len];
        }
    }

    private static double ComputePolyphonicMixLoss(
        float[] polyRefMix,
        List<float[]> renderedVoices,
        List<PolyVoiceState> voices,
        Dictionary<int, float[]> trackRefScaled,
        byte chipMasterVol,
        uint sampleRate,
        bool is6581 = false)
    {
        if (polyRefMix.Length == 0 || renderedVoices.Count == 0)
            return 1.0;

        int len = polyRefMix.Length;
        float masterGain = Math.Clamp(chipMasterVol, (byte)1, (byte)15) / 15.0f;

        // C5: 1:1 hardware-summed SID mix scaled by $D418 chip master volume (NO TrackProminence weighting!).
        var sidMix = new float[len];
        var sidByTrack = new Dictionary<int, float[]>(trackRefScaled.Count);
        for (int vi = 0; vi < renderedVoices.Count; vi++)
        {
            var rv = renderedVoices[vi];
            int trk = voices[vi].TrackIndex;
            if (!sidByTrack.TryGetValue(trk, out var trkBuf))
            {
                trkBuf = new float[len];
                sidByTrack[trk] = trkBuf;
            }
            int n = Math.Min(len, rv.Length);
            for (int i = 0; i < n; i++)
            {
                float s = rv[i] * masterGain;
                sidMix[i] += s;
                trkBuf[i] += s;
            }
        }

        // Measure raw RMS, peak, and DC offset BEFORE unit-RMS normalization,
        // accounting for the 1.9 dB 6581 vs 8580 hardware calibration offset.
        double chipCalGain = is6581
            ? Math.Pow(10.0, (LoudnessProfiler.CalibrationOffset6581Db - LoudnessProfiler.CalibrationOffset8580Db) / 20.0)
            : 1.0;
        var (refMean, refPeak) = MeasureMeanAndPeak(polyRefMix);
        var (sidMean, sidPeak) = MeasureMeanAndPeak(sidMix);

        double refRms = CoreAudioMath.ComputeRms(polyRefMix);
        double sidRms = CoreAudioMath.ComputeRms(sidMix);
        if (refRms < 1e-6 || sidRms < 1e-6)
            return 2.0;

        // 1. 16-frame temporal RMS envelope L1 error
        const int frames = 16;
        int hop = Math.Max(1, len / frames);
        double envErr = 0.0;
        for (int f = 0; f < frames; f++)
        {
            int s0 = f * hop;
            int s1 = Math.Min(len, s0 + hop);
            if (s1 <= s0) break;
            double eRef = CoreAudioMath.ComputeRms(polyRefMix.AsSpan(s0, s1 - s0)) / refRms;
            double eSid = CoreAudioMath.ComputeRms(sidMix.AsSpan(s0, s1 - s0)) / sidRms;
            envErr += Math.Abs(eRef - eSid);
        }
        envErr /= frames;

        // 2. Multi-frame 12-band log-magnitude spectral distance across attack + sustain + release windows
        const int fftLen = 1024;
        int maxStart = Math.Max(0, len - fftLen);
        int[] windowStarts =
        [
            0,
            Math.Clamp(len / 6, 0, maxStart),
            Math.Clamp(len / 3, 0, maxStart),
            Math.Clamp(len / 2, 0, maxStart),
            Math.Clamp((len * 3) / 4, 0, maxStart),
        ];

        double specErrSum = 0.0;
        int activeWindows = 0;
        int prevStart = -1;
        foreach (int ws in windowStarts)
        {
            if (ws == prevStart && activeWindows > 0)
                continue;
            prevStart = ws;
            int winCount = Math.Min(fftLen, len - ws);
            if (winCount < 64)
                continue;

            var refWin = polyRefMix.AsSpan(ws, winCount);
            var sidWin = sidMix.AsSpan(ws, winCount);
            if (CoreAudioMath.ComputeRms(refWin) < refRms * 1e-3 && CoreAudioMath.ComputeRms(sidWin) < sidRms * 1e-3)
                continue;

            var refSpec = CoreAudioMath.ComputeLogBandSpectrum(refWin, refRms, sampleRate);
            var sidSpec = CoreAudioMath.ComputeLogBandSpectrum(sidWin, sidRms, sampleRate);
            double frameErr = 0.0;
            for (int b = 0; b < refSpec.Length; b++)
                frameErr += Math.Abs(refSpec[b] - sidSpec[b]);
            specErrSum += frameErr / refSpec.Length;
            activeWindows++;
        }
        double specErr = activeWindows > 0 ? specErrSum / activeWindows : 0.0;

        // 3. Relative K-weighted loudness balance & pre-normalization gain-staging error across tracks
        double balanceErr = 0.0;
        double trackRmsRatioErr = 0.0;
        if (sidByTrack.Count >= 2)
        {
            var refDbByTrack = new Dictionary<int, double>(sidByTrack.Count);
            var sidDbByTrack = new Dictionary<int, double>(sidByTrack.Count);
            var refRmsByTrack = new Dictionary<int, double>(sidByTrack.Count);
            var sidRmsByTrack = new Dictionary<int, double>(sidByTrack.Count);
            foreach (var (trk, sidBuf) in sidByTrack)
            {
                if (!trackRefScaled.TryGetValue(trk, out var refBuf))
                    continue;
                refDbByTrack[trk] = LoudnessProfiler.MeasureKWeightedDb(refBuf, sampleRate);
                sidDbByTrack[trk] = LoudnessProfiler.MeasureKWeightedDb(sidBuf, sampleRate);
                refRmsByTrack[trk] = Math.Max(1e-6, CoreAudioMath.ComputeRms(refBuf));
                sidRmsByTrack[trk] = Math.Max(1e-6, CoreAudioMath.ComputeRms(sidBuf) * chipCalGain);
            }

            if (refDbByTrack.Count >= 2)
            {
                double meanRefDb = refDbByTrack.Values.Average();
                double meanSidDb = sidDbByTrack.Values.Average();
                double diffSum = 0.0;
                double rmsRatioDiffSum = 0.0;
                double sidCalTotRms = Math.Max(1e-6, sidRms * chipCalGain);
                foreach (int trk in refDbByTrack.Keys)
                {
                    double relRef = refDbByTrack[trk] - meanRefDb;
                    double relSid = sidDbByTrack[trk] - meanSidDb;
                    diffSum += Math.Abs(relSid - relRef);

                    double refRelDb = 20.0 * Math.Log10(refRmsByTrack[trk] / refRms);
                    double sidRelDb = 20.0 * Math.Log10(sidRmsByTrack[trk] / sidCalTotRms);
                    rmsRatioDiffSum += Math.Abs(sidRelDb - refRelDb);
                }
                balanceErr = Math.Min(1.5, (diffSum / refDbByTrack.Count) / 12.0);
                trackRmsRatioErr = Math.Min(1.5, (rmsRatioDiffSum / refDbByTrack.Count) / 12.0);
            }
        }

        // 4. Gentle continuous headroom & reference-relative DC/peak/level calibration term
        double refDcRatio = Math.Abs(refMean) / Math.Max(1e-6, refPeak);
        double sidDcRatio = Math.Abs(sidMean) / Math.Max(1e-6, sidPeak);
        double dcExcess = Math.Max(0.0, sidDcRatio - refDcRatio - 0.05);
        double peakExcess = Math.Max(0.0, sidPeak - Math.Max(refPeak, 0.90));
        double levelDiffDb = Math.Abs(20.0 * Math.Log10(Math.Max(1e-6, sidRms * chipCalGain) / refRms));
        double levelDrift = Math.Max(0.0, levelDiffDb - 6.0) / 18.0;
        double headroomErr = Math.Min(1.0, dcExcess * 2.5 + peakExcess * 3.0 + levelDrift * 0.35);
        double gainStagingErr = 0.55 * trackRmsRatioErr + 0.45 * headroomErr;

        return 0.45 * specErr + 0.27 * envErr + 0.18 * balanceErr + 0.10 * gainStagingErr;
    }

    private static (double Mean, double Peak) MeasureMeanAndPeak(ReadOnlySpan<float> buf)
    {
        if (buf.IsEmpty)
            return (0.0, 0.0);
        double sum = 0.0;
        double peak = 0.0;
        for (int i = 0; i < buf.Length; i++)
        {
            double s = float.IsFinite(buf[i]) ? buf[i] : 0.0;
            sum += s;
            double a = Math.Abs(s);
            if (a > peak)
                peak = a;
        }
        return (sum / buf.Length, peak);
    }


    private static unsafe float[] RenderSf2Cached(
        string sf2Path,
        int gmProgram,
        int pitch,
        float gateSec,
        int vel,
        bool legato,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> cache)
    {
        int gMs = Math.Max(10, (int)Math.Round(gateSec * 1000.0));
        var key = new Sf2ProbeKey(gmProgram, pitch, gMs, vel, legato);
        if (cache.TryGetValue(key, out var cached))
            return cached;

        float[] wav = SidFontRenderer.RenderSf2ReferenceMono(
            sf2Path,
            gmProgram,
            isPercussion: false,
            pitch,
            gMs / 1000.0f,
            sampleRate,
            vel,
            legato);
        cache[key] = wav;
        return wav;
    }

    private static void ApplyGenomeUpdateToInstrument(
        InstrumentDef inst,
        SongTables tables,
        TableEmitter emitter,
        in NativeSidGenome g,
        in NativeFilterSpec f,
        bool is6581,
        int midiPitch)
    {
        inst.Ad = g.Ad;
        inst.Sr = g.Sr;
        inst.GateTimer = g.GateTimer;
        inst.FirstWave = g.FirstWave;
        inst.WtPtr = emitter.AppendWavetable(tables, in g);
        inst.PtPtr = GenomeTables.GenomeUsesPulse(in g) ? emitter.AppendPulseTable(tables, in g) : 0;

        bool hasVib = g.VibDelay > 0 || g.HasVib != 0;
        inst.VibDelay = hasVib ? (g.VibDelay > 0 ? g.VibDelay : (byte)1) : (byte)0;
        // GT2 vibrato requires an even vib_cmp (& 0x7E) for symmetric up/down oscillation;
        // odd vib_cmp causes cumulative downward pitch drift on sustained notes.
        byte safeVibCmp = (byte)Math.Max(2, g.VibCmp & 0x7E);
        inst.StPtr = hasVib ? emitter.AppendVibratoSpeedRow(tables, safeVibCmp, g.VibShift) : 0;

        if (f.FiltEnabled != 0)
        {
            int ftPtr = emitter.AppendFilterProgram(tables, in f, is6581, midiPitch);
            inst.FtPtr = ftPtr;
            inst.IsPerNoteFilter = ftPtr > 0;
        }
        else
        {
            inst.FtPtr = 0;
            inst.IsPerNoteFilter = false;
        }
    }

    private static void ReprofileInstruments(
        HashSet<int> modifiedInstIds,
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections,
        List<InstrumentDef> instruments,
        SongTables tables,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        Dictionary<string, LoudnessProfileEntry> lufsProfiles,
        IProgress<MixOptimizationProgress>? progress = null)
    {
        var notesByInst = new Dictionary<int, List<(int Pitch, float GateSec)>>();
        var chipByInst = new Dictionary<int, int>();

        int ResolveSec(int row)
        {
            for (int si = 0; si < sections.Count; si++)
            {
                if (row >= sections[si].R0 && row < sections[si].R1)
                    return si;
            }
            return Math.Max(0, sections.Count - 1);
        }

        foreach (var ev in melodicEvents)
        {
            if (!eventInstMap.TryGetValue(ev.Id, out int iid) || iid < 1 || iid > instruments.Count)
                continue;
            if (!notesByInst.TryGetValue(iid, out var list))
            {
                list = [];
                notesByInst[iid] = list;
            }
            float gate = (float)Math.Clamp(Math.Max(1, ev.R1 - ev.R0) * secPerRow, 0.05, 3.0);
            list.Add((ev.Pitch, gate));
            if (!chipByInst.ContainsKey(iid))
            {
                if (instToChip.TryGetValue(iid, out int directChip))
                {
                    chipByInst[iid] = directChip;
                }
                else
                {
                    int secId = ResolveSec(ev.R0);
                    string disambig = BuildDisambiguatedProgKey(ev, shared: true);
                    string baseKey = BuildBaseProgKey(ev);
                    chipByInst[iid] = chipAffinityMap.TryGetValue((secId, disambig), out int dc)
                        ? dc
                        : chipAffinityMap.GetValueOrDefault((secId, baseKey), 0);
                }
            }
        }

        var targets = new HashSet<int>(modifiedInstIds);
        foreach (int iid in notesByInst.Keys)
        {
            if (!lufsProfiles.ContainsKey(iid.ToString(CultureInfo.InvariantCulture)))
                targets.Add(iid);
        }

        int reprofileIdx = 0;
        int reprofileTotal = Math.Max(1, targets.Count);
        foreach (int iid in targets)
        {
            if (iid < 1 || iid > instruments.Count)
                continue;
            var inst = instruments[iid - 1];
            int pct = 94 + (int)Math.Round(5.0 * reprofileIdx / reprofileTotal);
            progress?.Report(new MixOptimizationProgress(pct, "Finalize", $"LUFS profile {reprofileIdx + 1}/{reprofileTotal}: {inst.Name}"));
            reprofileIdx++;
            int cIdx = Math.Clamp(chipByInst.GetValueOrDefault(iid, instToChip.GetValueOrDefault(iid, 0)), 0, chipModels.Length - 1);
            bool is6581 = DualSid.Is6581(chipModels[cIdx]);

            try
            {
                var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, multispeed);
                if (inst.PrimaryLayerVol is >= 1 and < 15)
                {
                    int baseS = (g.Sr >> 4) & 0x0F;
                    int baseR = g.Sr & 0x0F;
                    if (baseS > 0)
                    {
                        int scS = Math.Max(1, Math.Min(baseS, (int)(baseS * (inst.PrimaryLayerVol / 15.0) + 0.5)));
                        g.Sr = (byte)((scS << 4) | baseR);
                    }
                }
                List<(int Pitch, float GateSec)> sampleNotes = notesByInst.TryGetValue(iid, out var raw)
                    ? raw.GroupBy(n => n.Pitch).OrderBy(gr => gr.Key).Select(gr => gr.ElementAt(gr.Count() / 2)).Take(8).ToList()
                    : [];
                var prof = LoudnessProfiler.MeasureGenomeProfile(in g, in f, is6581, sampleNotes, multispeed);
                inst.LufsProfile = prof;
                lufsProfiles[iid.ToString(CultureInfo.InvariantCulture)] = prof;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Trace.TraceWarning($"[SongMixPostOptimizer] LUFS re-profile skipped for inst {iid} ({inst.Name}): {ex.Message}");
                progress?.Report(new MixOptimizationProgress(pct, "Finalize", $"LUFS profile skipped ({inst.Name}): {ex.Message}"));
            }
        }
    }

}
