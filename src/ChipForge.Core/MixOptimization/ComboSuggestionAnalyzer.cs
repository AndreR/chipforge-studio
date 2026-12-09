using System.Globalization;
using System.Runtime.InteropServices;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

/// <summary>
/// Result of building a song-local combo <see cref="InstrumentDef"/> from a <see cref="ComboInstrumentSuggestion"/>.
/// </summary>
public sealed record BuiltComboInstrument(
    int InstrumentId,
    InstrumentDef Instrument,
    float InitLoss,
    float BestLoss,
    NativeSidGenome Genome,
    NativeFilterSpec Filter);

/// <summary>
/// Detects track pairs/triplets eligible for Combo Instrument consolidation (via existing <c>combo:*</c>
/// SidFont entries or newly synthesized song-local combos) and builds song-local combo patches.
/// </summary>
public static class ComboSuggestionAnalyzer
{
    public const double MinRhythmicOverlapRatio = 0.55;

    /// <summary>
    /// Scans melodic tracks across <paramref name="events"/> and <paramref name="phrases"/> for combo consolidation
    /// candidates under voice pressure or filter contention.
    /// </summary>
    public static List<ComboInstrumentSuggestion> Analyze(
        IReadOnlyList<QuantizedEvent> events,
        IReadOnlyList<MusicalPhrase> phrases,
        int numSids,
        SidFontStack? sidFontStack = null,
        int multispeed = 1)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(phrases);

        int safeNumSids = Math.Clamp(numSids, 1, 3);
        int voiceBudgetThreshold = safeNumSids * DualSid.VoicesPerSid - 1;

        var melodic = new List<QuantizedEvent>();
        var percRows = new HashSet<int>();
        foreach (var ev in events)
        {
            if (ev.IsDrum || ev.RawDrumNote.HasValue)
            {
                for (int r = ev.R0; r < ev.R1; r++)
                    percRows.Add(r);
            }
            else
            {
                melodic.Add(ev);
            }
        }

        if (melodic.Count == 0)
            return [];

        // Track-level statistics
        var trackEvents = melodic
            .GroupBy(e => e.Trk)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.R0).ToList());

        if (trackEvents.Count < 2)
            return [];

        var trackOnsetRows = new Dictionary<int, HashSet<int>>(trackEvents.Count);
        var trackActivePitchAtRow = new Dictionary<int, Dictionary<int, int>>(trackEvents.Count);
        var trackDomProg = new Dictionary<int, int>(trackEvents.Count);
        var trackFilterNeed = new Dictionary<int, bool>(trackEvents.Count);

        foreach (var (trk, evs) in trackEvents)
        {
            var onsets = new HashSet<int>();
            var pitchAt = new Dictionary<int, int>();
            var progCounts = new Dictionary<int, int>();
            foreach (var ev in evs)
            {
                onsets.Add(ev.R0);
                progCounts[ev.Prog] = progCounts.GetValueOrDefault(ev.Prog) + 1;
                for (int r = ev.R0; r < ev.R1; r++)
                    pitchAt.TryAdd(r, ev.Pitch);
            }
            trackOnsetRows[trk] = onsets;
            trackActivePitchAtRow[trk] = pitchAt;
            int domProg = progCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
            trackDomProg[trk] = domProg;

            bool needsFilt = false;
            if (sidFontStack is not null)
            {
                var cell = sidFontStack.ResolveGmProgram(domProg, "mid", "long", "mid", "retrigger", multispeed)?.Cell;
                if (cell is not null && cell.Tiers.Count > 0)
                {
                    var bestTier = cell.Tiers.OrderBy(t => t.Loss).First();
                    needsFilt = bestTier.NeedsFilter;
                }
            }
            trackFilterNeed[trk] = needsFilt;
        }

        // Compute global peak simultaneous voices (including drums if present) and filter contention.
        int maxRow = melodic.Max(e => e.R1);
        var voiceLoadAtRow = new int[maxRow + 1];
        foreach (var trkPitch in trackActivePitchAtRow.Values)
        {
            foreach (int r in trkPitch.Keys)
            {
                if ((uint)r < (uint)voiceLoadAtRow.Length)
                    voiceLoadAtRow[r]++;
            }
        }
        int peakMelodicVoices = voiceLoadAtRow.Length > 0 ? voiceLoadAtRow.Max() : 0;
        bool hasPerc = percRows.Count > 0;
        int peakTotalVoices = peakMelodicVoices + (hasPerc ? 1 : 0);
        int totalFilteredTracks = trackFilterNeed.Values.Count(f => f);
        bool hasVoicePressure = peakTotalVoices > voiceBudgetThreshold;

        var trackList = trackEvents.Keys.OrderBy(t => t).ToList();
        var pairCandidates = new List<(int A, int B, double Overlap, bool IsParallel, bool HasStackCombo, SidFontEntry? StackEntry)>();

        for (int i = 0; i < trackList.Count; i++)
        {
            int trkA = trackList[i];
            var onA = trackOnsetRows[trkA];
            var pitA = trackActivePitchAtRow[trkA];
            if (onA.Count < 2 || pitA.Count == 0)
                continue;

            for (int j = i + 1; j < trackList.Count; j++)
            {
                int trkB = trackList[j];
                var onB = trackOnsetRows[trkB];
                var pitB = trackActivePitchAtRow[trkB];
                if (onB.Count < 2 || pitB.Count == 0)
                    continue;

                double onsetOverlap = ComputeOnsetOverlapRatio(onA, onB);
                double parallelRatio = ComputeParallelIntervalOverlapRatio(pitA, pitB, out bool isParallel);

                int[] progs = new[] { trackDomProg[trkA], trackDomProg[trkB] }.Distinct().OrderBy(p => p).ToArray();
                SidFontEntry? stackCombo = (sidFontStack is not null && progs.Length >= 2)
                    ? sidFontStack.ResolveComboPrograms(progs, multispeed)
                    : null;

                double effectiveOverlap = Math.Max(onsetOverlap, isParallel ? parallelRatio : 0.0);
                if (effectiveOverlap < MinRhythmicOverlapRatio && stackCombo is null)
                    continue;

                // M1: Require voice pressure or real chip filter contention (totalFilteredTracks > safeNumSids)
                // unless an existing SidFont combo matches strongly.
                bool hasFilterContention = totalFilteredTracks > safeNumSids && trackFilterNeed[trkA] && trackFilterNeed[trkB];
                bool pairContention = hasVoicePressure || hasFilterContention;
                if (!pairContention && stackCombo is null)
                    continue;

                if (effectiveOverlap >= MinRhythmicOverlapRatio || (stackCombo is not null && effectiveOverlap >= 0.40))
                {
                    pairCandidates.Add((trkA, trkB, effectiveOverlap, isParallel, stackCombo is not null, stackCombo));
                }
            }
        }

        var suggestions = new List<ComboInstrumentSuggestion>();
        var usedTracks = new HashSet<int>();

        // Sort highest-value candidates first (existing SidFont combo match + filter contention + highest overlap).
        foreach (var cand in pairCandidates
            .OrderByDescending(c => c.HasStackCombo ? 1 : 0)
            .ThenByDescending(c => (trackFilterNeed[c.A] && trackFilterNeed[c.B]) ? 1 : 0)
            .ThenByDescending(c => c.Overlap))
        {
            if (usedTracks.Contains(cand.A) || usedTracks.Contains(cand.B))
                continue;

            var groupTracks = new List<int> { cand.A, cand.B };

            // Check if a 3rd track also overlaps strongly with both A and B (triplet consolidation).
            foreach (int trkC in trackList)
            {
                if (trkC == cand.A || trkC == cand.B || usedTracks.Contains(trkC))
                    continue;
                double ovAC = Math.Max(
                    ComputeOnsetOverlapRatio(trackOnsetRows[cand.A], trackOnsetRows[trkC]),
                    ComputeParallelIntervalOverlapRatio(trackActivePitchAtRow[cand.A], trackActivePitchAtRow[trkC], out _));
                double ovBC = Math.Max(
                    ComputeOnsetOverlapRatio(trackOnsetRows[cand.B], trackOnsetRows[trkC]),
                    ComputeParallelIntervalOverlapRatio(trackActivePitchAtRow[cand.B], trackActivePitchAtRow[trkC], out _));
                if (ovAC >= MinRhythmicOverlapRatio && ovBC >= MinRhythmicOverlapRatio)
                {
                    groupTracks.Add(trkC);
                    break;
                }
            }

            foreach (int t in groupTracks)
                usedTracks.Add(t);

            var gmProgs = groupTracks.Select(t => trackDomProg[t]).Distinct().OrderBy(p => p).ToList();
            SidFontEntry? tripletStackCombo = (sidFontStack is not null && gmProgs.Count >= 2)
                ? sidFontStack.ResolveComboPrograms(gmProgs, multispeed)
                : cand.StackEntry;

            int voiceSavings = groupTracks.Count - 1;
            bool savesFilter = groupTracks.Count(t => trackFilterNeed[t]) >= 2;
            double estGain = Math.Round(0.08 * voiceSavings + (savesFilter ? 0.10 : 0.0) + (cand.Overlap - 0.50) * 0.25, 3);

            string progNames = string.Join(" + ", gmProgs.Select(SidFontGmCatalog.GetMelodicName));
            string label = tripletStackCombo is not null
                ? tripletStackCombo.Name
                : progNames;

            string reason = tripletStackCombo is not null
                ? $"Matches SidFont combo '{tripletStackCombo.Id}' with {cand.Overlap:P0} rhythmic overlap (saves {voiceSavings} voice{(voiceSavings > 1 ? "s" : "")})."
                : $"{cand.Overlap:P0} {(cand.IsParallel ? "parallel-interval / unison " : "")}rhythmic overlap under {(savesFilter ? "filter contention & " : "")}voice pressure (saves {voiceSavings} voice{(voiceSavings > 1 ? "s" : "")}).";

            string idKey = string.Join("-", groupTracks);
            string baseSuggestionId = $"combo_{idKey}_{string.Join("_", gmProgs)}";
            string suggestionId = tripletStackCombo is not null
                ? $"{baseSuggestionId}|sidfont:{tripletStackCombo.Id}"
                : baseSuggestionId;
            suggestions.Add(new ComboInstrumentSuggestion
            {
                SuggestionId = suggestionId,
                TrackIndices = groupTracks,
                GmPrograms = gmProgs,
                Label = label,
                Reason = reason,
                EstimatedVoiceSavings = voiceSavings,
                EstimatedLossGain = Math.Max(0.01, estGain),
                IsApplied = false,
                BuiltInstrumentId = null,
                OverlapRatio = cand.Overlap,
                IsParallelInterval = cand.IsParallel,
                SavesFilterContention = savesFilter,
                MatchedSidFontComboId = tripletStackCombo?.Id,
            });
        }

        return suggestions;
    }

    /// <summary>
    /// Renders a real multi-layer SF2 combo reference and runs <see cref="NativeDsp.chipforge_optimize_instrument_ex"/>
    /// to create a song-local <see cref="InstrumentDef"/> (<c>IsSongLocalCombo = true</c>) without modifying the base <c>.sidfont</c>.
    /// </summary>
    public static unsafe BuiltComboInstrument? BuildSongLocalComboInstrument(
        ComboInstrumentSuggestion suggestion,
        IReadOnlyList<QuantizedEvent> songEvents,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string? sf2Path,
        string sidModel,
        int multispeed,
        AutotuneEffort effort = AutotuneEffort.Normal,
        SidFontStack? sidFontStack = null,
        double brightness = 0.0)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        ArgumentNullException.ThrowIfNull(songEvents);
        ArgumentNullException.ThrowIfNull(instruments);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(emitter);

        if (suggestion.TrackIndices.Count == 0)
            return null;

        var trackSet = suggestion.TrackIndices.ToHashSet();
        var comboEvs = songEvents.Where(e => !e.IsDrum && !e.RawDrumNote.HasValue && trackSet.Contains(e.Trk)).ToList();
        if (comboEvs.Count == 0)
            return null;

        // Estimate secPerRow fallback if not known directly: clamp gate duration from R1-R0 assuming ~0.125s/row if no raw timing,
        // or derive directly from RawEnd - RawStk if available (Wait: QuantizedEvent has RawStk / RawEnd in ticks or seconds?
        // Actually QuantizedEvent has R0/R1; use 0.125s/row when caller didn't pass secPerRow, or compute via overload!).
        return BuildSongLocalComboInstrument(
            suggestion,
            songEvents,
            secPerRow: 0.125,
            instruments,
            tables,
            emitter,
            sf2Path,
            sidModel,
            multispeed,
            effort,
            sidFontStack,
            brightness);
    }

    /// <summary>
    /// Overload of <see cref="BuildSongLocalComboInstrument"/> accepting explicit <paramref name="secPerRow"/> for exact gate duration probes.
    /// </summary>
    public static unsafe BuiltComboInstrument? BuildSongLocalComboInstrument(
        ComboInstrumentSuggestion suggestion,
        IReadOnlyList<QuantizedEvent> songEvents,
        double secPerRow,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string? sf2Path,
        string sidModel,
        int multispeed,
        AutotuneEffort effort = AutotuneEffort.Normal,
        SidFontStack? sidFontStack = null,
        double brightness = 0.0)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        ArgumentNullException.ThrowIfNull(songEvents);
        ArgumentNullException.ThrowIfNull(instruments);
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(emitter);

        if (suggestion.TrackIndices.Count == 0)
            return null;

        double safeSecPerRow = Math.Clamp(secPerRow, 0.002, 1.0);
        var trackSet = suggestion.TrackIndices.ToHashSet();
        var byTrack = songEvents
            .Where(e => !e.IsDrum && !e.RawDrumNote.HasValue && trackSet.Contains(e.Trk))
            .GroupBy(e => e.Trk)
            .ToList();
        if (byTrack.Count == 0)
            return null;

        var allComboEvs = byTrack.SelectMany(g => g).ToList();
        var sortedPitches = allComboEvs.Select(e => e.Pitch).OrderBy(p => p).ToArray();
        var sortedGates = allComboEvs.Select(e => Math.Max(1, e.R1 - e.R0) * safeSecPerRow).OrderBy(g => g).ToArray();
        var sortedVels = allComboEvs.Select(e => Math.Clamp(e.Vel, 1, 127)).OrderBy(v => v).ToArray();

        int medPitch = sortedPitches[sortedPitches.Length / 2];
        float medGate = (float)Math.Clamp(sortedGates[sortedGates.Length / 2], 0.12, 1.80);
        byte medVel = (byte)sortedVels[sortedVels.Length / 2];

        // Build SidFontComboLayers per track using real median pitch offset & expression gain.
        var comboLayers = new List<SidFontComboLayer>(byTrack.Count);
        double maxExpr = 0.0;
        var trackStats = new List<(int Prog, int MedPitch, double Expr)>(byTrack.Count);
        foreach (var grp in byTrack)
        {
            var evs = grp.ToList();
            int domProg = evs.GroupBy(e => e.Prog).OrderByDescending(g => g.Count()).First().Key;
            int trkMedPitch = evs.Select(e => e.Pitch).OrderBy(p => p).ElementAt(evs.Count / 2);
            double trkMedDyn = evs.Select(e => Math.Clamp(e.Dyn, 0.1, 1.0)).OrderBy(d => d).ElementAt(evs.Count / 2);
            int trkMedVel = evs.Select(e => Math.Clamp(e.Vel, 1, 127)).OrderBy(v => v).ElementAt(evs.Count / 2);
            double expr = (trkMedVel / 127.0) * trkMedDyn;
            maxExpr = Math.Max(maxExpr, expr);
            trackStats.Add((domProg, trkMedPitch, expr));
        }

        foreach (var ts in trackStats)
        {
            float gain = (float)Math.Clamp(ts.Expr / Math.Max(0.1, maxExpr), 0.35, 1.0);
            int transpose = Math.Clamp(ts.MedPitch - medPitch, -24, 24);
            comboLayers.Add(new SidFontComboLayer
            {
                Bank = 0,
                Program = Math.Clamp(ts.Prog, 0, 127),
                Gain = gain,
                Transpose = transpose,
            });
        }

        bool is6581 = sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);
        byte chipFlag = is6581 ? (byte)1 : (byte)0;
        string chipName = is6581 ? "6581" : "8580";

        string cleanLabel = string.IsNullOrWhiteSpace(suggestion.Label)
            ? $"Combo {string.Join("+", suggestion.GmPrograms)}"
            : suggestion.Label.Trim();
        string instName = cleanLabel.Length > 15 ? cleanLabel[..15] : cleanLabel;

        // C7: Resolve matched combo:* SidFont entry via SuggestionId (|sidfont:<id>) or combo program lookup.
        string regHint = SidFontAutotuneHook.ClassifyRegister(medPitch);
        string durHint = SidFontAutotuneHook.ClassifyDuration(medGate);
        string velHint = SidFontAutotuneHook.ClassifyVelocity(medVel, 0.85);
        string cellKey = SidFontCellKey.Format(regHint, durHint, velHint, "retrigger");

        SidFontEntry? existingCombo = null;
        if (sidFontStack is not null)
        {
            string? matchedId = ParseMatchedSidFontEntryId(suggestion.SuggestionId);
            if (!string.IsNullOrWhiteSpace(matchedId))
                existingCombo = sidFontStack.ResolveById(matchedId, multispeed)?.Entry;
            existingCombo ??= sidFontStack.ResolveComboPrograms(comboLayers.Select(l => l.Program), multispeed);
        }

        SidFontCell? matchedCell = existingCombo is not null
            ? SidFontStack.ResolveCell(existingCombo, regHint, durHint, velHint, "retrigger")?.Cell
            : null;
        SidFontTier? matchedTier = matchedCell is not null
            ? (SidFontStack.SelectBestTier(matchedCell, 3, [chipName], filterAllowed: true, 16)?.Tier
                ?? matchedCell.Tiers.OrderBy(t => t.Loss).FirstOrDefault())
            : null;

        bool hasValidSf2 = !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path);
        if (!hasValidSf2 && existingCombo is not null && matchedTier is { Layers.Count: > 0 })
        {
            // Direct export of matched SidFont combo entry without requiring a .sf2 file.
            return ExportMatchedSidFontComboDirectly(
                existingCombo,
                matchedCell!,
                matchedTier,
                cellKey,
                instName,
                suggestion.GmPrograms,
                instruments,
                tables,
                emitter,
                is6581,
                medPitch,
                multispeed);
        }

        if (!NativeDsp.IsAvailable())
            return null;

        var preset = SearchOptionsPresets.Get(effort);
        uint sampleRate = Math.Max(22050u, preset.SampleRateHint);
        uint iterations = effort switch
        {
            AutotuneEffort.Fast or AutotuneEffort.Draft => 64u,
            AutotuneEffort.Normal => 120u,
            _ => 200u,
        };

        float[] refWav = SidFontRenderer.RenderSf2ComboReferenceMono(
            sf2Path ?? string.Empty,
            comboLayers,
            medPitch,
            medGate,
            medGate + 0.35f,
            sampleRate,
            medVel);
        if (refWav.Length == 0)
            return null;

        // Warm-start from existing combo:* entry or lead program in SidFontStack.
        NativeSidGenome seedG = BuildDefaultComboSeed(medGate);
        NativeFilterSpec seedF = default;
        if (matchedTier is { Layers.Count: > 0 })
        {
            seedG = matchedTier.Layers[0].ResolveGenome();
            seedF = matchedTier.Layers[0].ResolveFilter();
        }
        else if (sidFontStack is not null && suggestion.GmPrograms.Count > 0)
        {
            var warm = SidFontAutotuneHook.ResolveWarmStartSeed(
                sidFontStack, suggestion.GmPrograms[0], regHint, durHint, velHint, "retrigger", [chipName], filterAllowed: true);
            if (warm is { } w)
            {
                seedG = w.Genome;
                seedF = w.Filter;
            }
        }

        if (seedF.FiltEnabled != 0 && (seedF.FiltVoiceMask & 0x07) is 0 or 0x01)
            seedF = seedF with { FiltVoiceMask = 0x07 };

        seedG.MaxGateSec = medGate;
        var sample = new NativeNoteSample
        {
            MidiPitch = medPitch,
            GateSec = medGate,
            VelocityDyn = Math.Clamp(medVel / 127f, 0.25f, 1.0f),
        };

        var searchOpts = preset.Options;
        searchOpts.EnableGreenfield = 1;
        searchOpts.EnableAnalyticalSeeds = 1;

        NativeSidGenome bestG;
        float initLoss;
        float bestLoss;
        var waveHandle = GCHandle.Alloc(refWav, GCHandleType.Pinned);
        try
        {
            float* pWav = (float*)waveHandle.AddrOfPinnedObject();
            nuint wavLen = (nuint)refWav.Length;
            int rc = NativeDsp.chipforge_optimize_instrument_ex(
                &pWav,
                &wavLen,
                &sample,
                1,
                in seedG,
                in seedF,
                iterations,
                0xC0B0_1234_5678_9ABCuL ^ (uint)medPitch,
                1,
                sampleRate,
                chipFlag,
                Math.Max(1, multispeed),
                (float)brightness,
                out bestG,
                out initLoss,
                out bestLoss,
                in searchOpts);

            if (rc != 0)
                return null;
        }
        finally
        {
            if (waveHandle.IsAllocated)
                waveHandle.Free();
        }

        int? instIdOpt = GenomeTables.ExportGenomeAsInstrument(
            instruments,
            tables,
            emitter,
            in bestG,
            instName,
            baseProg: suggestion.GmPrograms.Count > 0 ? suggestion.GmPrograms[0] : null,
            isPerc: false,
            perNoteFilter: seedF.FiltEnabled != 0 ? seedF : null,
            is6581: is6581,
            midiPitch: medPitch);

        if (instIdOpt is not { } instId)
            return null;

        InstrumentDef inst = instruments[instId - 1];
        inst.IsSongLocalCombo = true;
        inst.SidFontEntryId = $"songlocal:combo:{SidFontEntry.BuildComboProgramKey(suggestion.GmPrograms)}";
        inst.SidFontCellKey = SidFontCellKey.Format(
            SidFontAutotuneHook.ClassifyRegister(medPitch),
            SidFontAutotuneHook.ClassifyDuration(medGate),
            SidFontAutotuneHook.ClassifyVelocity(medVel, 0.85),
            "retrigger");
        inst.SidFontTierKind = seedF.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v;
        inst.LufsProfile = LoudnessProfiler.MeasureGenomeProfile(in bestG, in seedF, is6581, Math.Max(1, multispeed));

        return new BuiltComboInstrument(instId, inst, initLoss, bestLoss, bestG, seedF);
    }

    private static string? ParseMatchedSidFontEntryId(string? suggestionId)
    {
        if (string.IsNullOrWhiteSpace(suggestionId))
            return null;
        const string marker = "|sidfont:";
        int idx = suggestionId.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            return null;
        string id = suggestionId[(idx + marker.Length)..].Trim();
        return id.Length > 0 ? id : null;
    }

    private static BuiltComboInstrument? ExportMatchedSidFontComboDirectly(
        SidFontEntry entry,
        SidFontCell cell,
        SidFontTier tier,
        string cellKey,
        string instName,
        IReadOnlyList<int> gmPrograms,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        bool is6581,
        int medPitch,
        int multispeed)
    {
        var layer0 = tier.Layers[0];
        var g0 = layer0.ResolveGenome();
        var f0 = tier.NeedsFilter ? layer0.ResolveFilter() : default;
        if (f0.FiltEnabled != 0 && (f0.FiltVoiceMask & 0x07) is 0 or 0x01)
            f0 = f0 with { FiltVoiceMask = 0x07 };

        int? instIdOpt = GenomeTables.ExportGenomeAsInstrument(
            instruments,
            tables,
            emitter,
            in g0,
            instName,
            baseProg: gmPrograms.Count > 0 ? gmPrograms[0] : null,
            isPerc: false,
            perNoteFilter: f0.FiltEnabled != 0 ? f0 : null,
            is6581: is6581,
            midiPitch: medPitch);

        if (instIdOpt is not { } instId)
            return null;

        var inst = instruments[instId - 1];
        inst.IsSongLocalCombo = true;
        inst.PrimaryLayerVol = Math.Clamp(layer0.LayerVol, (byte)1, (byte)15);
        inst.SidFontEntryId = entry.Id;
        inst.SidFontCellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
        inst.SidFontTierKind = tier.Kind;

        if (tier.Layers.Count > 1 && instruments.Count + tier.Layers.Count - 1 <= Gt2Constants.MaxInstruments)
        {
            bool isCross = tier.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v || tier.Chips.Count > 1;
            var extra = new List<ExtraVoiceLayerSpec>(tier.Layers.Count - 1);
            for (int li = 1; li < tier.Layers.Count; li++)
            {
                var sl = tier.Layers[li];
                var sg = sl.ResolveGenome();
                var sf = tier.NeedsFilter ? sl.ResolveFilter() : default;
                if (sf.FiltEnabled != 0 && (sf.FiltVoiceMask & 0x07) is 0 or 0x01)
                    sf = sf with { FiltVoiceMask = 0x07 };
                bool s6581 = sl.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);

                int? subIdOpt = GenomeTables.ExportGenomeAsInstrument(
                    instruments,
                    tables,
                    emitter,
                    in sg,
                    $"SL{li} {instName}" is { Length: > 15 } s ? s[..15] : $"SL{li} {instName}",
                    baseProg: gmPrograms.Count > 0 ? gmPrograms[0] : null,
                    isPerc: false,
                    perNoteFilter: sf.FiltEnabled != 0 ? sf : null,
                    is6581: s6581,
                    midiPitch: medPitch);
                if (subIdOpt is { } subId)
                {
                    instruments[subId - 1].PrimaryLayerVol = Math.Clamp(sl.LayerVol, (byte)1, (byte)15);
                    instruments[subId - 1].SidFontEntryId = entry.Id;
                    instruments[subId - 1].SidFontCellKey = inst.SidFontCellKey;
                    instruments[subId - 1].SidFontTierKind = tier.Kind;
                    extra.Add(new ExtraVoiceLayerSpec(subId, isCross, li, sl.DetuneCents, Math.Clamp(sl.LayerVol, (byte)1, (byte)15)));
                }
            }
            if (extra.Count > 0)
            {
                inst.ExtraLayers = extra;
                inst.DualLayerInstId = extra[0].InstId;
            }
        }

        if (NativeDsp.IsAvailable())
        {
            inst.LufsProfile = LoudnessProfiler.MeasureGenomeProfile(in g0, in f0, is6581, Math.Max(1, multispeed));
        }
        else
        {
            double avgLufs = Math.Clamp(-16.0 - (tier.LoudnessDb ?? cell.LoudnessDb), -35.0, -4.0);
            inst.LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = Math.Round(avgLufs, 1) };
        }

        _ = cellKey;
        return new BuiltComboInstrument(instId, inst, tier.Loss, tier.Loss, g0, f0);
    }

    private static double ComputeOnsetOverlapRatio(HashSet<int> onA, HashSet<int> onB)
    {
        int minCount = Math.Min(onA.Count, onB.Count);
        if (minCount == 0)
            return 0.0;

        int hits = 0;
        foreach (int r in onA)
        {
            if (onB.Contains(r) || onB.Contains(r - 1) || onB.Contains(r + 1))
                hits++;
        }
        return Math.Min(1.0, hits / (double)minCount);
    }

    private static double ComputeParallelIntervalOverlapRatio(
        Dictionary<int, int> pitA,
        Dictionary<int, int> pitB,
        out bool isParallel)
    {
        int minRows = Math.Min(pitA.Count, pitB.Count);
        if (minRows == 0)
        {
            isParallel = false;
            return 0.0;
        }

        int sharedRows = 0;
        int parallelRows = 0;
        foreach (var (r, pA) in pitA)
        {
            if (!pitB.TryGetValue(r, out int pB))
                continue;
            sharedRows++;
            int iv = Math.Abs(pA - pB) % 12;
            // Unison/octave (0), minor/major 3rd (3,4), fourth (5), fifth (7), minor/major 6th (8,9)
            if (iv is 0 or 3 or 4 or 5 or 7 or 8 or 9)
                parallelRows++;
        }

        double overlap = sharedRows / (double)minRows;
        isParallel = sharedRows >= 4 && (parallelRows / (double)sharedRows) >= 0.70;
        return overlap;
    }

    private static unsafe NativeSidGenome BuildDefaultComboSeed(float gateSec)
    {
        var g = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0x97,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0680,
            PtLfoTicks = 24,
            PtLfoSpeed = 6,
            VibCmp = 4,
            VibShift = 4,
            RingModRatio = 1.498f,
            MaxGateSec = gateSec,
            DurRows = -1,
        };
        g.WtWave[0] = 0x41;
        g.WtNote[0] = 0x00;
        return g;
    }
}
