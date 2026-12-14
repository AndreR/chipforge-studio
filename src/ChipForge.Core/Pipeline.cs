using System.Diagnostics;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public static class ExternalTools
{
    public static string ResolveExecutable(string? explicitPath, string envVar, string defaultName, params string[] fallbackCandidates)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (File.Exists(explicitPath))
                return explicitPath;
            if (Path.IsPathRooted(explicitPath) || explicitPath.IndexOfAny(['/', '\\']) >= 0)
                return explicitPath;
        }
        var env = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        // Check PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var sep = OperatingSystem.IsWindows() ? ';' : ':';
        var exeSuffix = OperatingSystem.IsWindows() && !defaultName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? ".exe" : "";
        foreach (var dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            var cand = Path.Combine(dir.Trim(), defaultName + exeSuffix);
            if (File.Exists(cand))
                return cand;
        }

        foreach (var cand in fallbackCandidates)
        {
            if (!string.IsNullOrWhiteSpace(cand) && File.Exists(cand))
                return cand;
        }
        return defaultName + exeSuffix;
    }

    public static (int ExitCode, string Output) RunProcess(string exe, IEnumerable<string> args, string? workingDir = null, IReadOnlyDictionary<string, string>? envVars = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrWhiteSpace(workingDir))
            psi.WorkingDirectory = workingDir;
        if (envVars is not null)
        {
            foreach (var kv in envVars)
                psi.Environment[kv.Key] = kv.Value;
        }
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exe}'");
        var stderrTask = proc.StandardError.ReadToEndAsync();
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = stderrTask.GetAwaiter().GetResult();
        proc.WaitForExit();
        return (proc.ExitCode, (stdout + "\n" + stderr).Trim());
    }
}

public sealed class ConversionPipeline
{
    private readonly IAccompanimentStyleRegistry _accompanimentRegistry;
    private readonly IAutotuneHook? _autotuneHook;

    public ConversionPipeline(
        IAccompanimentStyleRegistry? accompanimentRegistry = null,
        IAutotuneHook? autotuneHook = null)
    {
        _accompanimentRegistry = accompanimentRegistry ?? AccompanimentStyleRegistry.CreateDefault();
        _autotuneHook = autotuneHook;
    }

    public IAccompanimentStyleRegistry AccompanimentRegistry => _accompanimentRegistry;

    public static QualityScoreReport ComputeQualityScore(
        double durSec,
        int totalNotes,
        double pct3v,
        double bassSopOverlap,
        int pitchSpan,
        int uniquePitches,
        int uniqueDurs,
        int percHits,
        double noteRetention,
        int zxSize)
    {
        if (totalNotes == 0)
        {
            return new QualityScoreReport
            {
                Total = 0.0,
                Tier = "C (Keine Noten)",
                Breakdown = new QualityScoreBreakdown(),
            };
        }

        double pts3v = Math.Min(20.0, (pct3v / 0.55) * 20.0);
        double ptsOverlap = Math.Min(10.0, (bassSopOverlap / 0.45) * 10.0);
        double polyScore = pts3v + ptsOverlap;

        double ptsSpan = Math.Min(12.0, (pitchSpan / 26.0) * 12.0);
        double ptsUniqP = Math.Min(8.0, (uniquePitches / 16.0) * 8.0);
        double harmonicScore = ptsSpan + ptsUniqP;

        double percRate = percHits / Math.Max(1.0, durSec);
        double ptsRet = Math.Min(8.0, Math.Max(0.0, (noteRetention - 0.35) / 0.60) * 8.0);
        double noPercScore = Math.Min(12.0, (uniqueDurs / 6.0) * 12.0) + ptsRet;
        double rhythmScore;
        if (percHits <= 0)
        {
            rhythmScore = noPercScore;
        }
        else
        {
            double ptsRhythmVarP = Math.Min(8.0, (uniqueDurs / 6.0) * 8.0);
            double ptsPercFull = percRate <= 1.2
                ? 12.0
                : Math.Max(4.0, 12.0 - 8.0 * ((percRate - 1.2) / 1.3));
            double percModeScore = ptsRhythmVarP + ptsPercFull;
            double wPerc = Math.Min(1.0, percRate / 0.15);
            rhythmScore = (1.0 - wPerc) * noPercScore + wPerc * percModeScore;
        }

        double durScore;
        if (durSec is >= 65.0 and <= 240.0)
            durScore = 15.0;
        else if (durSec < 65.0)
            durScore = durSec > 20.0 ? Math.Max(2.0, 2.0 + 13.0 * ((durSec - 20.0) / 45.0)) : 2.0;
        else
            durScore = Math.Max(2.0, 15.0 - 13.0 * ((durSec - 240.0) / 150.0));

        double footScore;
        if (zxSize <= 0)
            footScore = 0.0;
        else if (zxSize <= 1800)
            footScore = 15.0;
        else if (zxSize <= 3200)
            footScore = Math.Max(1.0, 15.0 - 14.0 * ((zxSize - 1800.0) / 1400.0));
        else
            footScore = 1.0;

        double total = MusicMath.Round(polyScore + harmonicScore + rhythmScore + durScore + footScore, 1);
        string tier = total >= 88.0 ? "S (Kernstück-Kandidat)"
            : total >= 78.0 ? "A (Sehr gutes Stadt-Theme)"
            : total >= 65.0 ? "B (Solide / Floppy-Soundtrack)"
            : "C (Einfach / Monoton)";

        return new QualityScoreReport
        {
            Total = total,
            Tier = tier,
            Breakdown = new QualityScoreBreakdown
            {
                Polyphony = MusicMath.Round(polyScore, 1),
                Harmonic = MusicMath.Round(harmonicScore, 1),
                RhythmPerc = MusicMath.Round(rhythmScore, 1),
                Duration = MusicMath.Round(durScore, 1),
                Footprint = MusicMath.Round(footScore, 1),
            }
        };
    }

    public ConversionResult Convert(ConversionOptions opts, Action<string>? log = null, CancellationToken ct = default)
    {
        log ??= Console.WriteLine;
        ct.ThrowIfCancellationRequested();

        int numSids = Math.Clamp(opts.NumSids, 1, 3);
        int numCh = numSids * 3;
        var chipModels = DualSid.ResolveSidModels(
            opts.SidModel.ToCliString(),
            numSids,
            opts.SidModels?.Select(m => m.ToCliString()));
        string sidModel = chipModels[0];
        int multispeed = Math.Clamp(opts.Multispeed, 0, 16);
        bool isNtsc = opts.VideoStandard == VideoStandard.Ntsc;

        string sngPath = opts.SngPath ?? Path.ChangeExtension(opts.MidiPath, ".sng");
        if (sngPath.EndsWith(".sid", StringComparison.OrdinalIgnoreCase))
            sngPath = Path.ChangeExtension(sngPath, ".sng");
        sngPath = SidTables.MakeGt2SafeSngPath(sngPath);

        if (opts.StandaloneSong is { } standalone)
            return ConvertStandaloneSong(opts, standalone, sngPath, numSids, numCh, sidModel, chipModels, multispeed, log);

        if (opts.Subtunes is { Count: > 1 })
        {
            var (multiTitle, multiAuthor, multiCopy) = ResolveSongMetadata(opts);
            return ConvertStandaloneMultiSubtune(
                opts, fallbackSpec: null, sngPath, multiTitle, multiAuthor, multiCopy,
                numSids, numCh, sidModel, chipModels, multispeed, importedSng: null, log);
        }

        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        ct.ThrowIfCancellationRequested();
        var tracks = ApplyTrackOverridesToRawTracks(parsed.Tracks, opts.TrackOverrides);
        int division = parsed.Division;
        double bpm = parsed.MainBpm;
        var tempos = parsed.Tempos;
        var midiMeta = parsed.Metadata;
        string fname = Path.GetFileName(opts.MidiPath);

        string songTitle = opts.SongTitle ?? "";
        if (string.IsNullOrWhiteSpace(songTitle))
        {
            songTitle = System.Globalization.CultureInfo.InvariantCulture.TextInfo
                .ToTitleCase(Path.GetFileNameWithoutExtension(fname).Replace('_', ' '))
                .Trim();
            if (songTitle.Length > 31) songTitle = songTitle[..31];
        }

        string author = opts.Author ?? "";
        string copyright = opts.Copyright ?? "";
        if (string.IsNullOrWhiteSpace(author) || string.IsNullOrWhiteSpace(copyright))
        {
            var (autoAuthor, autoCopy) = MidiParser.ExtractMidiAuthorship(opts.MidiPath);
            if (string.IsNullOrWhiteSpace(author)) author = autoAuthor;
            if (string.IsNullOrWhiteSpace(copyright)) copyright = autoCopy;
        }

        int gridMaxRows = opts.MaxRamBytes.HasValue ? 2800 : 12000;
        double grid = MidiParser.DetectOptimalGrid(tracks, division, bpm, multispeed: multispeed, maxRows: gridMaxRows);
        var (baseEvents, minT, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: division, tempos: tempos, multispeed: multispeed, trackPan: trackPan, numSids: numSids);
        ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);
        midiMeta.MinTick = minT;

        var meter = MedievalTheory.ExtractMeterAndKey(midiMeta, opts.MidiPath, baseEvents, division, (int)Math.Round(grid));
        int detectedBarRows = meter.BarRows;
        double domUs = bpm > 10.0 ? (60_000_000.0 / bpm) : (tempos.Count > 0 ? tempos.Average(t => (double)t.TempoUs) : 500_000.0);
        double trueSecPerRow = Math.Clamp((grid / Math.Max(1, division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        SidFontStack? sidFontStack = opts.SidFontStack ?? SidFontStack.LoadFromPathSpec(opts.SidFontPath);
        AudioRefMap? audioRefMap = opts.AudioRefMap
            ?? (string.IsNullOrWhiteSpace(opts.AudioRefMapPath) ? null : AudioRefMap.Load(opts.AudioRefMapPath));
        bool useAutotunePipeline = opts.Autotune || sidFontStack is not null || audioRefMap is not null || _autotuneHook is not null;

        string modelsTag = chipModels.Distinct().Count() > 1 ? string.Join("+", chipModels) : sidModel;
        string sfTag = sidFontStack is not null ? $" | SidFont={sidFontStack.Packs.Count}pk" : "";
        string arTag = audioRefMap is not null ? $" | AudioRefs={audioRefMap.Melodic.Count}m+{audioRefMap.Drums.Count}d" : "";
        string atTag = opts.Autotune ? (opts.AutotuneAlways ? "ALWAYS" : "ON") : (audioRefMap is not null ? "AUDIO" : "OFF");
        log($"CHIPFORGE {fname} -> {Path.GetFileName(Path.ChangeExtension(sngPath, ".sid"))} [MOS {modelsTag} | {numCh}V | Autotune={atTag}{sfTag}{arTag}]");
        log($"  [1/3] MIDI-Analyse: {tracks.Count} Tracks, {bpm:F1} BPM, {meter.TsNum}/{meter.TsDen}, Grid={grid}, ~{origTotalRows} Rows");

        string resolvedStyle = "none";
        AutotuneResult? autotuneResult = null;

        PipelineRunOutput RunOnce(bool expandStrophes, bool enableMicroEq, int? autotuneMaxClusters, int srQuantizeStep, bool forceNoReverb)
        {
            ct.ThrowIfCancellationRequested();
            var qEvs = baseEvents.Select(e => e.Clone()).ToList();
            int totRows = origTotalRows;
            int? stropheStride = null;

            bool hasActiveSynthSlotInPlan = opts.StrophePlan?.Any(sp =>
                sp.AccompanimentSlots.Any(sl =>
                    !sl.Muted &&
                    sl.SourceTrackIndex is null &&
                    !string.Equals(sl.RoleId, "percussion", StringComparison.OrdinalIgnoreCase))) ?? false;

            if (opts.Accompany != AccompanimentMode.Off)
            {
                var ctx = new AccompanimentContext
                {
                    Events = qEvs,
                    TotalRows = totRows,
                    Division = division,
                    Grid = (int)Math.Round(grid),
                    MidiPath = opts.MidiPath,
                    Metadata = midiMeta,
                    NumSids = numSids,
                    Force = opts.Accompany == AccompanimentMode.On || hasActiveSynthSlotInPlan,
                    BarRows = meter.BarRows,
                    BeatRows = meter.BeatRows,
                    TsNum = meter.TsNum,
                    TsDen = meter.TsDen,
                    IsCompoundTriple = meter.IsCompoundDuple,
                };
                var style = _accompanimentRegistry.Resolve(opts.AccompanyStyle, ctx);
                var accRes = style.Generate(ctx);
                qEvs = accRes.Events;
                resolvedStyle = accRes.ResolvedStyleId;
                totRows = accRes.TotalRows > 0 ? accRes.TotalRows : totRows;
            }

            if (expandStrophes && (opts.Strophes != 1 || opts.StrophePlan is { Count: > 0 })
                && (opts.Accompany != AccompanimentMode.Off || opts.Strophes is >= 2 || opts.StrophePlan is { Count: > 0 }))
            {
                var effectivePlan = SanitizePlanForAccompanyMode(opts.StrophePlan, opts.Accompany);

                var stropheRes = MedievalTheory.ExpandShortPieceStrophes(
                    qEvs, origTotalRows, division, (int)Math.Round(grid), opts.MidiPath, midiMeta, resolvedStyle, numSids,
                    forcedStrophes: opts.Strophes, strophePlan: effectivePlan);
                qEvs = stropheRes.Events;
                totRows = stropheRes.NewTotalRows;
                stropheStride = stropheRes.StropheStride;
            }

            bool? effReverb = forceNoReverb ? false : opts.Reverb;
            IAutotuneHook? effectiveAutotuneHook = _autotuneHook ?? CreateEffectiveAutotuneHook(opts, sidFontStack, audioRefMap, log);

            var alloc = ChannelAllocator.AllocateThreeChannels(
                qEvs, totRows,
                autotune: useAutotunePipeline,
                secPerRow: trueSecPerRow,
                sidModel: sidModel,
                barRows: detectedBarRows,
                autotuneMaxClusters: autotuneMaxClusters,
                autotuneCache: autotuneResult,
                multispeed: multispeed,
                reverb: effReverb,
                maxRamBytes: opts.MaxRamBytes,
                voiceAlloc: opts.VoiceAlloc.ToCliString(),
                brightness: opts.Brightness,
                filterRouting: opts.FilterRouting.ToCliString(),
                audibilityMode: opts.AudibilityMode.ToCliString(),
                numSids: numSids,
                sidModels: chipModels,
                stereoStage: opts.StereoStage.ToCliString(),
                layering: opts.Layering,
                returnSounding: true,
                autotuneHook: effectiveAutotuneHook,
                isNtsc: isNtsc);

            bool is6581 = sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);
            HashSet<int>? manualIds = null;
            if (opts.CustomInstruments is { } midiCustom)
            {
                manualIds = PreviewAudioService.ApplyProjectInstrumentsToExport(
                    alloc.Instruments, alloc.Tables, midiCustom, is6581: is6581, standaloneMode: false);
            }

            var soundingQ = (alloc.SoundingEvents ?? [])
                .Select(s => new QuantizedEvent { R0 = s.R0, R1 = s.R1, Pitch = s.Pitch, Prog = s.Prog, Dyn = s.Dyn })
                .ToList();

            var (estSec, tempoLog) = ChannelAllocator.ApplyExpressiveMidiTempos(
                alloc.ChRows, tempos, minT, grid, division, totRows,
                overrideTempo: opts.TrackerTempo,
                quantizedEvents: soundingQ,
                origTotalRows: origTotalRows,
                stropheStride: stropheStride,
                enableMicroEq: enableMicroEq,
                noMasterVol: opts.NoMasterVol,
                tables: alloc.Tables,
                multispeed: multispeed,
                sidModel: sidModel,
                instruments: alloc.Instruments,
                sidModels: chipModels,
                isNtsc: isNtsc);

            TrackerCellOverride.ApplyTo(alloc.ChRows, opts.TrackerOverrides);
            var chRowsList = alloc.ChRows.Select(c => c.ToList()).ToList();

            if (srQuantizeStep > 0)
                CompactMinorSrChanges(chRowsList, alloc.Instruments, srQuantizeStep);

            if (!opts.TrackerTempo.HasValue)
            {
                var (compRows, compTot, nHalved) = Expression.CompactEvenBarsMultirate(
                    chRowsList, totRows, detectedBarRows, alloc.Tables, multispeed, alloc.Instruments);
                chRowsList = compRows;
                totRows = compTot;
                if (nHalved > 0)
                    log($"  [Multi-Rate Grid] {nHalved} Takte verlustfrei halbiert (-> {totRows} Rows).");
            }

            List<List<TrackerRow>> patterns;
            List<byte[]> chOrders;
            int optPatternLen;
            double bestReuse;
            if (opts.MutableArrangement is { Patterns.Count: > 0 } mutArr)
            {
                (patterns, chOrders, var mutChRows, totRows, optPatternLen, bestReuse) = BuildAndPruneMutableArrangement(
                    mutArr, numCh, trueSecPerRow, opts.VideoStandard, multispeed, opts.TrackerOverrides, injectInitialTempo: false);
                chRowsList = mutChRows.Select(c => c.ToList()).ToList();
            }
            else
            {
                (patterns, chOrders, optPatternLen, bestReuse) = PatternOptimizer.OptimizePatternsAndOrderlists(
                    chRowsList, totRows, opts.PatternLen, alloc.Instruments, alloc.Tables, opts.ChannelPatternLens);
            }

            var (pInsts, pPats, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(
                alloc.Instruments, patterns, alloc.Tables, multispeed, manualInstrumentIds: manualIds, isNtsc: isNtsc);
            var (lowInsts, lowPats, lowTables) = Gt2EffectLowering.LowerForSngExport(
                pInsts, pPats, pTables, [chOrders], log, reserveEmptyForTripleSid: numSids == 3);

            return new PipelineRunOutput(
                qEvs, totRows, chRowsList, alloc.Instruments, lowInsts, lowPats, chOrders, lowTables,
                estSec, tempoLog, optPatternLen, bestReuse);
        }

        PipelineRunOutput? output = null;
        bool didAdaptiveSnap = false;
        for (int gridTry = 0; gridTry < 4; gridTry++)
        {
            try
            {
                output = RunOnce(expandStrophes: true, enableMicroEq: true, null, 0, false);
                break;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("Could not find a valid pattern configuration") && gridTry < 3)
            {
                int barRSnap = (detectedBarRows >= 8 && detectedBarRows % 2 == 0) ? detectedBarRows : 0;
                if (!didAdaptiveSnap && barRSnap >= 8 && !opts.TrackerTempo.HasValue)
                {
                    didAdaptiveSnap = true;
                    var byTp = new Dictionary<(int, int), HashSet<int>>();
                    foreach (var ev in baseEvents)
                    {
                        var key = (ev.Trk, ev.Prog);
                        if (!byTp.TryGetValue(key, out var set)) { set = []; byTp[key] = set; }
                        set.Add(ev.R0);
                    }
                    var fastBars = new HashSet<int>();
                    foreach (var rset in byTp.Values)
                    {
                        var rs = rset.OrderBy(x => x).ToList();
                        for (int i = 0; i < rs.Count - 1; i++)
                        {
                            if (rs[i + 1] - rs[i] == 1)
                            {
                                fastBars.Add(rs[i] / barRSnap);
                                fastBars.Add(rs[i + 1] / barRSnap);
                            }
                        }
                    }
                    int nTotalBars = Math.Max(1, (origTotalRows + barRSnap - 1) / barRSnap);
                    if (fastBars.Count < (int)(nTotalBars * 0.80))
                    {
                        var snapped = new List<QuantizedEvent>(baseEvents.Count);
                        foreach (var ev in baseEvents)
                        {
                            var ec = ev.Clone();
                            int bIdx = ec.R0 / barRSnap;
                            if (!fastBars.Contains(bIdx))
                            {
                                int r0e = (ec.R0 / 2) * 2;
                                int r1e = Math.Max(r0e + 2, ((ec.R1 + 1) / 2) * 2);
                                ec.R0 = r0e;
                                ec.R1 = Math.Min(origTotalRows, r1e);
                            }
                            snapped.Add(ec);
                        }
                        baseEvents = snapped;
                        continue;
                    }
                }

                int nextGrid = (division >= 96 && division % 6 == 0 && Math.Abs(grid - (division / 6.0)) < 1.0)
                    ? Math.Max(1, division / 4)
                    : (int)Math.Round(grid * 2.0);
                grid = nextGrid;
                (baseEvents, minT, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
                    tracks, grid: grid, division: division, tempos: tempos, multispeed: multispeed, trackPan: trackPan, numSids: numSids);
                midiMeta.MinTick = minT;
                meter = MedievalTheory.ExtractMeterAndKey(midiMeta, opts.MidiPath, baseEvents, division, (int)Math.Round(grid));
                detectedBarRows = meter.BarRows;
                trueSecPerRow = Math.Clamp((grid / Math.Max(1, division)) * (domUs / 1_000_000.0), 0.04, 0.40);
                autotuneResult = null;
            }
        }

        if (output is null)
            throw new InvalidOperationException("Pipeline failed to produce valid pattern configuration.");

        var (okReloc, sidPath, binSize, zxSize) = SerializeAndRelocate(
            output, sngPath, songTitle, author, copyright, numSids, sidModel, chipModels, multispeed, opts.Sid2Address,
            opts.MaxRamBytes, opts.Gt2RelocPath, opts.Zx02Path, commit: true, isNtsc, log);

        if (opts.MaxRamBytes.HasValue && binSize > opts.MaxRamBytes.Value)
        {
            log($"  -> RAM budget exceeded ({binSize} B > {opts.MaxRamBytes.Value} B); trying Tier 1 compaction...");
            output = RunOnce(true, false, opts.Autotune ? 14 : null, 1, !opts.Reverb.HasValue);
            (okReloc, sidPath, binSize, zxSize) = SerializeAndRelocate(
                output, sngPath, songTitle, author, copyright, numSids, sidModel, chipModels, multispeed, opts.Sid2Address,
                opts.MaxRamBytes, opts.Gt2RelocPath, opts.Zx02Path, commit: true, isNtsc, log);

            if (binSize > opts.MaxRamBytes.Value)
            {
                log($"  -> Tier 1 still over budget ({binSize} B > {opts.MaxRamBytes.Value} B); trying Tier 2 compaction...");
                output = RunOnce(false, false, opts.Autotune ? 10 : null, 2, !opts.Reverb.HasValue);
                (okReloc, sidPath, binSize, zxSize) = SerializeAndRelocate(
                    output, sngPath, songTitle, author, copyright, numSids, sidModel, chipModels, multispeed, opts.Sid2Address,
                    opts.MaxRamBytes, opts.Gt2RelocPath, opts.Zx02Path, commit: true, isNtsc, log);
            }

            if (binSize > opts.MaxRamBytes.Value)
                throw new InvalidOperationException($"Relocated C64 RAM binary ({binSize} B) still exceeds --max-ram-bytes={opts.MaxRamBytes.Value} B.");
        }

        if (!okReloc)
            log(FormatRelocMissingWarn(numSids));

        var score = ComputeQualityScoreFromOutput(output, numCh, zxSize);
        string? zxOutPath = zxSize > 0 ? Path.ChangeExtension(sngPath, ".zx02") : null;
        return new ConversionResult
        {
            SngPath = sngPath,
            SidPath = okReloc && File.Exists(sidPath) && new FileInfo(sidPath).Length > 0 ? sidPath : null,
            Zx02Path = zxOutPath is not null && File.Exists(zxOutPath) ? zxOutPath : null,
            ResolvedAccompanyStyle = resolvedStyle,
            DurationSec = output.EstSec,
            RelocatedBytes = binSize,
            Zx02Bytes = zxSize,
            ScoreReport = score,
            RelocSucceeded = okReloc,
        };
    }

    private static ConversionResult ConvertStandaloneSong(
        ConversionOptions opts,
        StandaloneSongSpec spec,
        string sngPath,
        int numSids,
        int numCh,
        string sidModel,
        string[] chipModels,
        int multispeed,
        Action<string> log)
    {
        var (songTitle, author, copyright) = ResolveSongMetadata(opts);

        List<InstrumentDef> baseInstruments;
        SongTables baseTables;
        int totRows;
        double secPerRow;
        TrackerRow[][] chRows;
        MutableArrangementData? specArrangement = spec.Arrangement is { Patterns.Count: > 0 } ? spec.Arrangement : null;

        bool isImportedSng = !string.IsNullOrWhiteSpace(spec.ImportedSngPath) && File.Exists(spec.ImportedSngPath);
        ParsedSngSong? importedSng = null;
        if (isImportedSng)
        {
            importedSng = SngReader.ReadFile(spec.ImportedSngPath!, multispeed, spec.ImportedSngSubtuneIndex);
            numSids = Math.Clamp(importedSng.NumSids, 1, 3);
            numCh = numSids * 3;
            if (opts.Subtunes is { Count: > 1 })
                return ConvertStandaloneMultiSubtune(opts, spec, sngPath, songTitle, author, copyright, numSids, numCh, sidModel, chipModels, multispeed, importedSng, log);
            baseInstruments = importedSng.Instruments;
            baseTables = importedSng.Tables;
            secPerRow = importedSng.SecPerRow;
        }
        else
        {
            if (opts.Subtunes is { Count: > 1 })
                return ConvertStandaloneMultiSubtune(opts, spec, sngPath, songTitle, author, copyright, numSids, numCh, sidModel, chipModels, multispeed, null, log);
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), sidModel, multispeed);
            baseInstruments = built.Instruments;
            baseTables = built.Tables;
            secPerRow = spec.SecPerRow;
        }

        bool is6581 = sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);
        HashSet<int>? manualIds = null;
        if (opts.CustomInstruments is { } customInstData)
        {
            manualIds = PreviewAudioService.ApplyProjectInstrumentsToExport(
                baseInstruments, baseTables, customInstData,
                is6581: is6581, standaloneMode: true, isImportedSng: isImportedSng);
        }

        List<List<TrackerRow>> patterns;
        List<byte[]> chOrders;
        int optPatternLen;
        double bestReuse;

        if (specArrangement is not null)
        {
            (patterns, chOrders, chRows, totRows, optPatternLen, bestReuse) = BuildAndPruneMutableArrangement(
                specArrangement, numCh, secPerRow, opts.VideoStandard, multispeed, opts.TrackerOverrides, injectInitialTempo: true);
        }
        else
        {
            if (importedSng is not null)
            {
                totRows = Math.Max(importedSng.TotalRows, spec.TotalRows);
                chRows = new TrackerRow[numCh][];
                for (int ch = 0; ch < numCh; ch++)
                {
                    var col = new TrackerRow[totRows];
                    var src = ch < importedSng.ExpandedRows.Length ? importedSng.ExpandedRows[ch] : [];
                    for (int r = 0; r < totRows; r++)
                        col[r] = r < src.Length ? src[r] : new TrackerRow { Note = Gt2Constants.NoteRest };
                    chRows[ch] = col;
                }
            }
            else
            {
                totRows = spec.TotalRows;
                chRows = new TrackerRow[numCh][];
                for (int ch = 0; ch < numCh; ch++)
                {
                    var col = new TrackerRow[totRows];
                    for (int r = 0; r < totRows; r++)
                        col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };
                    chRows[ch] = col;
                }
            }
            TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);
            InjectInitialTempoIfMissing(chRows, numCh, totRows, secPerRow, opts.VideoStandard, multispeed);

            var tempRowsList = chRows.Select(c => c.ToList()).ToList();
            (patterns, chOrders, optPatternLen, bestReuse) = PatternOptimizer.OptimizePatternsAndOrderlists(
                tempRowsList, totRows, opts.PatternLen, baseInstruments, baseTables, opts.ChannelPatternLens);
        }

        bool isNtsc = opts.VideoStandard == VideoStandard.Ntsc;
        var chRowsList = chRows.Select(c => c.ToList()).ToList();
        var (pInsts, pPats, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            baseInstruments, patterns, baseTables, multispeed, manualInstrumentIds: manualIds, isNtsc: isNtsc);
        var (lowInsts, lowPats, lowTables) = Gt2EffectLowering.LowerForSngExport(
            pInsts, pPats, pTables, [chOrders], log, reserveEmptyForTripleSid: numSids == 3);

        double estSec = totRows * secPerRow;
        var runOut = new PipelineRunOutput(
            [], totRows, chRowsList, baseInstruments, lowInsts, lowPats, chOrders, lowTables,
            estSec, [(0, spec.Bpm)], optPatternLen, bestReuse);

        log($"CHIPFORGE Standalone -> {Path.GetFileName(sngPath)} [MOS {sidModel} | {numCh}V | {spec.Bars} bars | {spec.Bpm:F0} BPM]");
        var (okReloc, sidPath, binSize, zxSize) = SerializeAndRelocate(
            runOut, sngPath, songTitle, author, copyright, numSids, sidModel, chipModels, multispeed, opts.Sid2Address,
            opts.MaxRamBytes, opts.Gt2RelocPath, opts.Zx02Path, commit: true, isNtsc, log);

        if (!okReloc)
        {
            if (opts.MaxRamBytes.HasValue && binSize > opts.MaxRamBytes.Value)
                log($"  -> WARN: Relocated C64 RAM binary ({binSize} B) exceeds --max-ram-bytes={opts.MaxRamBytes.Value} B; .sid not written.");
            else
                log(FormatRelocMissingWarn(numSids));
        }

        string? zxOutPath = zxSize > 0 ? Path.ChangeExtension(sngPath, ".zx02") : null;
        return new ConversionResult
        {
            SngPath = sngPath,
            SidPath = okReloc && File.Exists(sidPath) && new FileInfo(sidPath).Length > 0 ? sidPath : null,
            Zx02Path = zxOutPath is not null && File.Exists(zxOutPath) ? zxOutPath : null,
            ResolvedAccompanyStyle = "standalone",
            DurationSec = estSec,
            RelocatedBytes = binSize,
            Zx02Bytes = zxSize,
            RelocSucceeded = okReloc,
        };
    }

    private static (string SongTitle, string Author, string Copyright) ResolveSongMetadata(ConversionOptions opts)
    {
        bool hasMidi = !string.IsNullOrWhiteSpace(opts.MidiPath) && File.Exists(opts.MidiPath);
        string songTitle = opts.SongTitle ?? "";
        if (string.IsNullOrWhiteSpace(songTitle))
        {
            if (hasMidi)
            {
                string fname = Path.GetFileName(opts.MidiPath);
                songTitle = System.Globalization.CultureInfo.InvariantCulture.TextInfo
                    .ToTitleCase(Path.GetFileNameWithoutExtension(fname).Replace('_', ' '))
                    .Trim();
            }
            else
            {
                songTitle = "Untitled SID";
            }
        }
        else
        {
            songTitle = songTitle.Trim();
        }
        if (songTitle.Length > 31) songTitle = songTitle[..31];

        string author = opts.Author ?? "";
        string copyright = opts.Copyright ?? "";
        if (hasMidi && (string.IsNullOrWhiteSpace(author) || string.IsNullOrWhiteSpace(copyright)))
        {
            var (autoAuthor, autoCopy) = MidiParser.ExtractMidiAuthorship(opts.MidiPath);
            if (string.IsNullOrWhiteSpace(author)) author = autoAuthor;
            if (string.IsNullOrWhiteSpace(copyright)) copyright = autoCopy;
        }
        return (songTitle, author, copyright);
    }

    internal static ConversionOptions BuildMidiSubtune0Options(
        ConversionOptions opts,
        SubtuneEntry sub,
        int numSids,
        int multispeed,
        MutableArrangementData? subMutArr,
        bool isActiveSubtune = true) => new()
    {
        MidiPath = opts.MidiPath,
        SongTitle = opts.SongTitle,
        Author = opts.Author,
        Copyright = opts.Copyright,
        SidModel = opts.SidModel,
        SidModels = opts.SidModels,
        NumSids = numSids,
        Sid2Address = opts.Sid2Address,
        StereoStage = opts.StereoStage,
        Multispeed = multispeed,
        TrackerTempo = opts.TrackerTempo,
        PatternLen = opts.PatternLen,
        ChannelPatternLens = sub.ChannelPatternLens ?? (isActiveSubtune ? opts.ChannelPatternLens : null),
        VoiceAlloc = opts.VoiceAlloc,
        Reverb = opts.Reverb,
        AudibilityMode = opts.AudibilityMode,
        Accompany = opts.Accompany,
        AccompanyStyle = opts.AccompanyStyle,
        Strophes = opts.Strophes,
        StrophePlan = opts.StrophePlan,
        Autotune = opts.Autotune,
        AutotuneAlways = opts.AutotuneAlways,
        AutotuneEffort = opts.AutotuneEffort,
        AutotuneIterations = opts.AutotuneIterations,
        AutotuneSeed = opts.AutotuneSeed,
        SidFontStack = opts.SidFontStack,
        SidFontPath = opts.SidFontPath,
        AudioRefMap = opts.AudioRefMap,
        AudioRefMapPath = opts.AudioRefMapPath,
        SoundFontPath = opts.SoundFontPath,
        Brightness = opts.Brightness,
        FilterRouting = opts.FilterRouting,
        Layering = opts.Layering,
        MaxRamBytes = opts.MaxRamBytes,
        NoMasterVol = opts.NoMasterVol,
        VideoStandard = opts.VideoStandard,
        CustomInstruments = opts.CustomInstruments,
        TrackOverrides = opts.TrackOverrides,
        TrackerOverrides = sub.TrackerOverrides.Count > 0 ? sub.TrackerOverrides : null,
        MutableArrangement = subMutArr,
    };

    private static ConversionResult ConvertStandaloneMultiSubtune(
        ConversionOptions opts,
        StandaloneSongSpec? fallbackSpec,
        string sngPath,
        string songTitle,
        string author,
        string copyright,
        int numSids,
        int numCh,
        string sidModel,
        string[] chipModels,
        int multispeed,
        ParsedSngSong? importedSng,
        Action<string> log)
    {
        bool hasMidiSubtune = importedSng is null
            && opts.Subtunes!.Any(s => s.StandaloneSong is null)
            && !string.IsNullOrWhiteSpace(opts.MidiPath)
            && File.Exists(opts.MidiPath);

        List<InstrumentDef> baseInstruments;
        SongTables baseTables;
        bool is6581 = sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);
        HashSet<int>? manualIds = null;

        if (importedSng is not null)
        {
            baseInstruments = importedSng.Instruments;
            baseTables = importedSng.Tables;
            if (opts.CustomInstruments is { } customInstData)
            {
                manualIds = PreviewAudioService.ApplyProjectInstrumentsToExport(
                    baseInstruments, baseTables, customInstData,
                    is6581: is6581, standaloneMode: true, isImportedSng: true);
            }
        }
        else if (hasMidiSubtune)
        {
            // Seeded from the MIDI subtune allocation below so MIDI instruments & tables stay authoritative.
            baseInstruments = [];
            baseTables = new SongTables();
        }
        else
        {
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), sidModel, multispeed);
            baseInstruments = built.Instruments;
            baseTables = built.Tables;
            if (opts.CustomInstruments is { } customInstData)
            {
                manualIds = PreviewAudioService.ApplyProjectInstrumentsToExport(
                    baseInstruments, baseTables, customInstData,
                    is6581: is6581, standaloneMode: true, isImportedSng: false);
            }
        }

        bool isNtsc = opts.VideoStandard == VideoStandard.Ntsc;
        int maxSubtunes = numSids == 3 ? Gt2Constants.MaxSubtunes / 2 : Gt2Constants.MaxSubtunes;
        if (opts.Subtunes!.Count > maxSubtunes)
        {
            throw new ArgumentException(
                $"GTS5 subtune count {opts.Subtunes.Count} exceeds limit {maxSubtunes} for {numSids}-SID export.",
                nameof(opts));
        }

        var pooledPatterns = new List<List<TrackerRow>>();
        var patLookup = new Dictionary<PatternKey, int>();
        var subtuneOrders = new List<IReadOnlyList<byte[]>>(opts.Subtunes.Count);
        double totalEstSec = 0.0;

        bool midiBaseSeeded = false;
        for (int subIdx = 0; subIdx < opts.Subtunes.Count; subIdx++)
        {
            var sub = opts.Subtunes[subIdx];
            bool isMidiSub = sub.StandaloneSong is null
                && importedSng is null
                && !string.IsNullOrWhiteSpace(opts.MidiPath);
            bool useMidiSourceForSub = isMidiSub && File.Exists(opts.MidiPath);
            MutableArrangementData? subMutArr = sub.MutableArrangement is { Patterns.Count: > 0 } subArr0
                ? subArr0
                : ((isMidiSub || subIdx == 0) && opts.StandaloneSong is null && opts.MutableArrangement is { Patterns.Count: > 0 } rootMutArr
                    ? rootMutArr
                    : null);

            int totRows;
            double secPerRow;
            List<List<TrackerRow>> subPatterns;
            List<byte[]> remappedOrders;
            IReadOnlySet<int>? referencedPids = null;

            if (useMidiSourceForSub)
            {
                var midiSubOpts = BuildMidiSubtune0Options(
                    opts, sub, numSids, multispeed, subMutArr, isActiveSubtune: opts.StandaloneSong is null);
                var midiPrep = PreviewAudioService.PrepareSidAllocation(midiSubOpts);
                if (!midiBaseSeeded)
                {
                    baseInstruments = midiPrep.Alloc.Instruments.Select(i => i.Clone()).ToList();
                    baseTables = midiPrep.Alloc.Tables.Clone();
                    if (opts.CustomInstruments is { } midiCustom)
                    {
                        manualIds = PreviewAudioService.ApplyProjectInstrumentsToExport(
                            baseInstruments, baseTables, midiCustom,
                            is6581: is6581, standaloneMode: false);
                    }
                    if (!baseInstruments.Any(i => i.Id == 1))
                    {
                        int initWtPtr = 0;
                        byte firstWave = 0x41;
                        if (baseTables.WtL.Count + 2 <= Gt2Constants.MaxTableRows)
                        {
                            initWtPtr = baseTables.WtL.Count + 1;
                            baseTables.WtL.Add(0x41); baseTables.WtR.Add(0x00);
                            baseTables.WtL.Add(Gt2Constants.TableEndJump); baseTables.WtR.Add((byte)initWtPtr);
                            firstWave = 0x09;
                        }
                        baseInstruments.Add(new InstrumentDef
                        {
                            Id = 1,
                            Name = "Init SID",
                            Ad = 0x1A,
                            Sr = 0xA6,
                            FirstWave = firstWave,
                            GateTimer = 0x02,
                            VibDelay = 0x14,
                            WtPtr = initWtPtr,
                        });
                        baseInstruments.Sort((a, b) => a.Id.CompareTo(b.Id));
                    }
                    midiBaseSeeded = true;
                }

                secPerRow = midiPrep.SecPerRow;
                if (subMutArr is not null)
                {
                    List<MutableChannelOrderList> workingOrders;
                    (subPatterns, workingOrders, _, totRows) = BuildFromMutableArrangement(
                        subMutArr, numCh, secPerRow, opts.VideoStandard, multispeed, sub.TrackerOverrides, injectInitialTempo: false);
                    referencedPids = CollectReferencedPatternIds(workingOrders);
                    remappedOrders = PoolAndRemapMutableOrders(
                        subPatterns, workingOrders, pooledPatterns, patLookup, referencedPids,
                        maxPatterns: Gt2Constants.MaxPatterns, subtuneIndexForError: subIdx,
                        reserveEmptyForTripleSid: numSids == 3);
                }
                else
                {
                    totRows = midiPrep.TotRows;
                    var chRowsList = midiPrep.Alloc.ChRows.Select(c => c.ToList()).ToList();
                    var patLens = sub.ChannelPatternLens ?? opts.ChannelPatternLens;
                    List<byte[]> subOrders;
                    (subPatterns, subOrders, _, _) = PatternOptimizer.OptimizePatternsAndOrderlists(
                        chRowsList, totRows, opts.PatternLen, baseInstruments, baseTables, patLens);
                    remappedOrders = PoolAndRemapPatterns(
                        subPatterns, subOrders, pooledPatterns, patLookup, referencedPids: null,
                        maxPatterns: Gt2Constants.MaxPatterns, subtuneIndexForError: subIdx,
                        reserveEmptyForTripleSid: numSids == 3);
                }
            }
            else if (isMidiSub)
            {
                if (subMutArr is null)
                    throw new FileNotFoundException($"MIDI source file for Subtune {subIdx + 1} not found: '{opts.MidiPath}'.", opts.MidiPath);

                if (!midiBaseSeeded)
                {
                    var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), sidModel, multispeed);
                    baseInstruments = built.Instruments;
                    baseTables = built.Tables;
                    if (opts.CustomInstruments is { } midiCustom)
                    {
                        manualIds = PreviewAudioService.ApplyProjectInstrumentsToExport(
                            baseInstruments, baseTables, midiCustom,
                            is6581: is6581, standaloneMode: false);
                    }
                    midiBaseSeeded = true;
                }
                secPerRow = opts.VideoStandard == VideoStandard.Ntsc ? 0.10 : 0.12;
                List<MutableChannelOrderList> workingOrders;
                (subPatterns, workingOrders, _, totRows) = BuildFromMutableArrangement(
                    subMutArr, numCh, secPerRow, opts.VideoStandard, multispeed, sub.TrackerOverrides, injectInitialTempo: false);
                referencedPids = CollectReferencedPatternIds(workingOrders);
                remappedOrders = PoolAndRemapMutableOrders(
                    subPatterns, workingOrders, pooledPatterns, patLookup, referencedPids,
                    maxPatterns: Gt2Constants.MaxPatterns, subtuneIndexForError: subIdx,
                    reserveEmptyForTripleSid: numSids == 3);
            }
            else
            {
                var subSpec = sub.StandaloneSong ?? fallbackSpec
                    ?? throw new InvalidOperationException($"Subtune {subIdx + 1} has no StandaloneSong or MIDI source.");
                MutableArrangementData? effectiveSubArr = subSpec.Arrangement is { Patterns.Count: > 0 } sArr
                    ? sArr
                    : subMutArr;

                if (effectiveSubArr is not null)
                {
                    secPerRow = (subIdx == 0 && importedSng is not null) ? importedSng.SecPerRow : subSpec.SecPerRow;
                    List<MutableChannelOrderList> workingOrders;
                    (subPatterns, workingOrders, _, totRows) = BuildFromMutableArrangement(
                        effectiveSubArr, numCh, secPerRow, opts.VideoStandard, multispeed, sub.TrackerOverrides, injectInitialTempo: true);
                    referencedPids = CollectReferencedPatternIds(workingOrders);
                    remappedOrders = PoolAndRemapMutableOrders(
                        subPatterns, workingOrders, pooledPatterns, patLookup, referencedPids,
                        maxPatterns: Gt2Constants.MaxPatterns, subtuneIndexForError: subIdx,
                        reserveEmptyForTripleSid: numSids == 3);
                }
                else
                {
                    var chRows = new TrackerRow[numCh][];
                    ParsedSngSong? subImported = subIdx == 0
                        ? importedSng
                        : (!string.IsNullOrWhiteSpace(subSpec.ImportedSngPath) && File.Exists(subSpec.ImportedSngPath)
                            ? SngReader.ReadFile(subSpec.ImportedSngPath, multispeed, subSpec.ImportedSngSubtuneIndex)
                            : null);
                    if (subImported is not null)
                    {
                        totRows = Math.Max(subImported.TotalRows, subSpec.TotalRows);
                        secPerRow = subImported.SecPerRow;
                        for (int ch = 0; ch < numCh; ch++)
                        {
                            var col = new TrackerRow[totRows];
                            var src = ch < subImported.ExpandedRows.Length ? subImported.ExpandedRows[ch] : [];
                            for (int r = 0; r < totRows; r++)
                                col[r] = r < src.Length ? src[r] : new TrackerRow { Note = Gt2Constants.NoteRest };
                            chRows[ch] = col;
                        }
                    }
                    else
                    {
                        totRows = subSpec.TotalRows;
                        secPerRow = subSpec.SecPerRow;
                        for (int ch = 0; ch < numCh; ch++)
                        {
                            var col = new TrackerRow[totRows];
                            for (int r = 0; r < totRows; r++)
                                col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };
                            chRows[ch] = col;
                        }
                    }

                    TrackerCellOverride.ApplyTo(chRows, sub.TrackerOverrides);
                    InjectInitialTempoIfMissing(chRows, numCh, totRows, secPerRow, opts.VideoStandard, multispeed);

                    var chRowsList = chRows.Select(c => c.ToList()).ToList();
                    var patLens = sub.ChannelPatternLens ?? opts.ChannelPatternLens;
                    List<byte[]> subOrders;
                    (subPatterns, subOrders, _, _) = PatternOptimizer.OptimizePatternsAndOrderlists(
                        chRowsList, totRows, opts.PatternLen, baseInstruments, baseTables, patLens);
                    remappedOrders = PoolAndRemapPatterns(
                        subPatterns, subOrders, pooledPatterns, patLookup, referencedPids: null,
                        maxPatterns: Gt2Constants.MaxPatterns, subtuneIndexForError: subIdx,
                        reserveEmptyForTripleSid: numSids == 3);
                }
            }

            subtuneOrders.Add(remappedOrders);
            totalEstSec += totRows * secPerRow;
        }

        var (pInsts, pPats, pTables) = TablePruner.PruneUnusedInstrumentsAndTables(
            baseInstruments, pooledPatterns, baseTables, multispeed, manualInstrumentIds: manualIds, isNtsc: isNtsc);
        var (lowInsts, lowPats, lowTables) = Gt2EffectLowering.LowerForSngExport(
            pInsts, pPats, pTables, subtuneOrders, log, reserveEmptyForTripleSid: numSids == 3);
        var pPatsRo = lowPats.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();

        byte[] sngBytes = DualSid.SerializeMultiSubtuneSng(
            songTitle, author, copyright,
            lowInsts, pPatsRo, subtuneOrders, lowTables,
            numSids: numSids, sidModel: sidModel, multispeed: multispeed, isNtsc: isNtsc);

        log($"CHIPFORGE Standalone ({opts.Subtunes.Count} Subtunes) -> {Path.GetFileName(sngPath)} [MOS {sidModel} | {numCh}V | {lowPats.Count} Patterns]");
        var (okReloc, sidPath, binSize, zxSize) = RelocateSngBytes(
            sngBytes, sngPath, numSids, sidModel, chipModels, multispeed, opts.Sid2Address,
            opts.MaxRamBytes, opts.Gt2RelocPath, opts.Zx02Path, commit: true, log, isNtsc: isNtsc);

        if (!okReloc)
        {
            if (opts.MaxRamBytes.HasValue && binSize > opts.MaxRamBytes.Value)
                log($"  -> WARN: Relocated C64 RAM binary ({binSize} B) exceeds --max-ram-bytes={opts.MaxRamBytes.Value} B; .sid not written.");
            else
                log(FormatRelocMissingWarn(numSids));
        }

        string? zxOutPath = zxSize > 0 ? Path.ChangeExtension(sngPath, ".zx02") : null;
        return new ConversionResult
        {
            SngPath = sngPath,
            SidPath = okReloc && File.Exists(sidPath) && new FileInfo(sidPath).Length > 0 ? sidPath : null,
            Zx02Path = zxOutPath is not null && File.Exists(zxOutPath) ? zxOutPath : null,
            ResolvedAccompanyStyle = "standalone",
            DurationSec = totalEstSec,
            RelocatedBytes = binSize,
            Zx02Bytes = zxSize,
            RelocSucceeded = okReloc,
        };
    }

    private static void InjectInitialTempoIfMissing(
        TrackerRow[][] chRows,
        int numCh,
        int totRows,
        double secPerRow,
        VideoStandard videoStandard,
        int multispeed)
    {
        if (totRows <= 0 || numCh <= 0) return;
        for (int r = 0; r < Math.Min(16, totRows); r++)
            for (int ch = 0; ch < numCh; ch++)
                if (chRows[ch][r].Cmd is Gt2Constants.CmdSetTempo or Gt2Constants.CmdFunkTempo)
                    return;

        if (chRows[0][0].Cmd == 0 && chRows[0][0].Data == 0)
        {
            double frameHz = videoStandard == VideoStandard.Ntsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
            double tickHz = frameHz * (multispeed == 0 ? 0.5 : Math.Max(1, multispeed));
            byte tempoTicks = (byte)Math.Clamp((int)Math.Round(secPerRow * tickHz), 3, 255);
            var r0 = chRows[0][0];
            r0.Cmd = Gt2Constants.CmdSetTempo;
            r0.Data = tempoTicks;
            chRows[0][0] = r0;
        }
    }

    private static (List<List<TrackerRow>> Patterns, List<byte[]> ChOrders, TrackerRow[][] ChRows, int TotRows, int OptPatternLen, double BestReuse)
        BuildAndPruneMutableArrangement(
            MutableArrangementData arr,
            int numCh,
            double secPerRow,
            VideoStandard videoStandard,
            int multispeed,
            IReadOnlyList<TrackerCellOverride>? overrides,
            bool injectInitialTempo)
    {
        var (rawPatterns, workingOrders, chRows, totRows) = BuildFromMutableArrangement(
            arr, numCh, secPerRow, videoStandard, multispeed, overrides, injectInitialTempo);
        var referencedPids = CollectReferencedPatternIds(workingOrders);
        var prunedPatterns = new List<List<TrackerRow>>(rawPatterns.Count);
        var chOrders = PoolAndRemapMutableOrders(
            rawPatterns, workingOrders, prunedPatterns, dedupLookup: null, referencedPids,
            Gt2Constants.MaxPatterns, subtuneIndexForError: null, reserveEmptyForTripleSid: numCh >= 9);
        if (prunedPatterns.Count == 0)
        {
            var empty = new TrackerRow[16];
            Array.Fill(empty, TrackerRow.Empty);
            prunedPatterns.Add([.. empty]);
        }
        int optPatternLen = Math.Clamp(MusicMath.RoundToInt(prunedPatterns.Average(p => p.Count)), 1, Gt2Constants.MaxPatternRows);
        int totalInstances = 0;
        foreach (var ord in chOrders)
        {
            for (int i = 0; i < ord.Length; i++)
            {
                byte b = ord[i];
                if (b == 0xFF) break;
                if (b < 0xD0) totalInstances++;
            }
        }
        double bestReuse = totalInstances > 0 ? Math.Max(0.0, (1.0 - (prunedPatterns.Count / (double)totalInstances)) * 100.0) : 0.0;
        return (prunedPatterns, chOrders, chRows, totRows, optPatternLen, bestReuse);
    }

    private static (List<List<TrackerRow>> Patterns, List<MutableChannelOrderList> WorkingOrders, TrackerRow[][] ChRows, int TotRows)
        BuildFromMutableArrangement(
            MutableArrangementData arr,
            int numCh,
            double secPerRow,
            VideoStandard videoStandard,
            int multispeed,
            IReadOnlyList<TrackerCellOverride>? overrides,
            bool injectInitialTempo)
    {
        var chRows = arr.ExpandToChannelRows(numCh, out int totRows);
        totRows = Math.Max(1, totRows);
        TrackerCellOverride.ApplyTo(chRows, overrides);
        if (injectInitialTempo)
            InjectInitialTempoIfMissing(chRows, numCh, totRows, secPerRow, videoStandard, multispeed);

        var patterns = arr.Patterns.Select(p => p.ToTrackerRows()).ToList();
        if (patterns.Count == 0)
        {
            var empty = new TrackerRow[16];
            Array.Fill(empty, TrackerRow.Empty);
            patterns.Add([.. empty]);
        }

        var workingOrders = new List<MutableChannelOrderList>(numCh);
        int? fallbackEmptyPid = null;
        for (int ch = 0; ch < numCh; ch++)
        {
            if (ch < arr.ChannelOrders.Count)
            {
                workingOrders.Add(arr.ChannelOrders[ch].Clone());
            }
            else
            {
                if (!fallbackEmptyPid.HasValue)
                {
                    for (int pid = 0; pid < patterns.Count; pid++)
                    {
                        if (DualSid.IsPatternEmpty(patterns[pid]))
                        {
                            fallbackEmptyPid = pid;
                            break;
                        }
                    }
                    if (!fallbackEmptyPid.HasValue)
                    {
                        var empty = new TrackerRow[16];
                        Array.Fill(empty, TrackerRow.Empty);
                        fallbackEmptyPid = patterns.Count;
                        patterns.Add([.. empty]);
                    }
                }

                int emptyLen = Math.Max(1, patterns[fallbackEmptyPid.Value].Count);
                int slotCount = Math.Max(1, (totRows + emptyLen - 1) / emptyLen);
                var slots = new List<MutableOrderSlot>(slotCount);
                for (int s = 0; s < slotCount; s++)
                    slots.Add(new MutableOrderSlot { PatternId = fallbackEmptyPid.Value, RepeatCount = 1, Transpose = 0 });
                workingOrders.Add(new MutableChannelOrderList { Slots = slots, LoopOrderIndex = 0 });
            }
        }

        var refCounts = new Dictionary<int, int>();
        foreach (var chOrd in workingOrders)
        {
            foreach (var sl in chOrd.Slots)
            {
                if (sl.PatternId >= 0 && sl.PatternId < patterns.Count)
                    refCounts[sl.PatternId] = refCounts.GetValueOrDefault(sl.PatternId) + 1;
            }
        }

        var materializedOverrides = new Dictionary<PatternKey, int>();

        static TrackerRow TransposeCell(TrackerRow cell, int delta)
        {
            if (delta != 0 && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                cell.Note = (byte)Math.Clamp(cell.Note + delta, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
            return cell;
        }

        static bool RowEquals(TrackerRow a, TrackerRow b) =>
            a.Note == b.Note && a.Inst == b.Inst && a.Cmd == b.Cmd && a.Data == b.Data;

        static bool RowsEqual(IReadOnlyList<TrackerRow> a, IReadOnlyList<TrackerRow> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (!RowEquals(a[i], b[i])) return false;
            }
            return true;
        }

        int AllocateOverridePattern(List<TrackerRow> rows)
        {
            var key = new PatternKey(rows);
            if (materializedOverrides.TryGetValue(key, out int existingPid))
                return existingPid;
            int newPid = patterns.Count;
            patterns.Add(rows);
            materializedOverrides[key] = newPid;
            return newPid;
        }

        for (int ch = 0; ch < numCh; ch++)
        {
            var chOrd = workingOrders[ch];
            if (chOrd.Slots.Count == 0)
                continue;

            int curRow = 0;
            var newSlots = new List<MutableOrderSlot>(chOrd.Slots.Count);
            var firstNewIndexByOrigSlot = new int[chOrd.Slots.Count];

            for (int s = 0; s < chOrd.Slots.Count; s++)
            {
                firstNewIndexByOrigSlot[s] = newSlots.Count;
                var sl = chOrd.Slots[s];
                int pid = sl.PatternId;
                bool validPid = pid >= 0 && pid < patterns.Count;
                List<TrackerRow> basePat = validPid ? patterns[pid] : [.. Enumerable.Repeat(TrackerRow.Empty, 16)];
                int pLen = Math.Max(1, basePat.Count);
                int rep = Math.Clamp(sl.RepeatCount, 1, 16);
                int transp = Math.Clamp(sl.Transpose, -16, 14);

                var repeatRows = new List<TrackerRow>[rep];
                var repeatMatchesBase = new bool[rep];
                bool anyDiff = false;

                for (int rIdx = 0; rIdx < rep; rIdx++)
                {
                    int repStart = curRow + rIdx * pLen;
                    bool matches = true;
                    var rowsForRep = new List<TrackerRow>(pLen);
                    for (int pr = 0; pr < pLen; pr++)
                    {
                        int dstR = repStart + pr;
                        TrackerRow baseRow = pr < basePat.Count ? basePat[pr] : TrackerRow.Empty;
                        TrackerRow expected = TransposeCell(baseRow, transp);
                        if (dstR < totRows)
                        {
                            TrackerRow actual = chRows[ch][dstR];
                            if (RowEquals(actual, expected))
                            {
                                rowsForRep.Add(baseRow);
                            }
                            else
                            {
                                matches = false;
                                rowsForRep.Add(TransposeCell(actual, -transp));
                            }
                        }
                        else
                        {
                            rowsForRep.Add(baseRow);
                        }
                    }
                    repeatRows[rIdx] = rowsForRep;
                    repeatMatchesBase[rIdx] = matches;
                    if (!matches) anyDiff = true;
                }

                curRow += pLen * rep;

                if (!anyDiff)
                {
                    newSlots.Add(sl);
                    continue;
                }

                bool allRepsSame = true;
                for (int rIdx = 1; rIdx < rep; rIdx++)
                {
                    if (!RowsEqual(repeatRows[0], repeatRows[rIdx]))
                    {
                        allRepsSame = false;
                        break;
                    }
                }

                if (allRepsSame)
                {
                    int targetPid;
                    if (validPid && refCounts.GetValueOrDefault(pid) == 1)
                    {
                        patterns[pid] = repeatRows[0];
                        targetPid = pid;
                    }
                    else
                    {
                        if (validPid)
                            refCounts[pid] = Math.Max(0, refCounts.GetValueOrDefault(pid) - 1);
                        targetPid = AllocateOverridePattern(repeatRows[0]);
                    }
                    newSlots.Add(new MutableOrderSlot
                    {
                        PatternId = targetPid,
                        RepeatCount = rep,
                        Transpose = sl.Transpose,
                    });
                }
                else
                {
                    // Different repeat iterations of this slot diverged: unroll and coalesce adjacent identical repeats.
                    if (validPid && repeatMatchesBase.All(m => !m))
                        refCounts[pid] = Math.Max(0, refCounts.GetValueOrDefault(pid) - 1);

                    int rIdx = 0;
                    while (rIdx < rep)
                    {
                        int runLen = 1;
                        while (rIdx + runLen < rep && RowsEqual(repeatRows[rIdx], repeatRows[rIdx + runLen]))
                            runLen++;

                        int runPid = repeatMatchesBase[rIdx] && validPid
                            ? pid
                            : AllocateOverridePattern(repeatRows[rIdx]);
                        newSlots.Add(new MutableOrderSlot
                        {
                            PatternId = runPid,
                            RepeatCount = runLen,
                            Transpose = sl.Transpose,
                        });
                        rIdx += runLen;
                    }
                }
            }

            int origLoop = Math.Clamp(chOrd.LoopOrderIndex, 0, chOrd.Slots.Count - 1);
            chOrd.Slots = newSlots;
            chOrd.LoopOrderIndex = newSlots.Count > 0 ? firstNewIndexByOrigSlot[origLoop] : 0;
        }

        return (patterns, workingOrders, chRows, totRows);
    }

    private static HashSet<int> CollectReferencedPatternIds(IReadOnlyList<MutableChannelOrderList> orders)
    {
        var usedSet = new HashSet<int>();
        foreach (var ord in orders)
        {
            foreach (var sl in ord.Slots)
                usedSet.Add(sl.PatternId);
        }
        return usedSet;
    }

    private static Dictionary<int, int> PoolPatternSubset(
        IReadOnlyList<List<TrackerRow>> subPatterns,
        List<List<TrackerRow>> targetPatterns,
        Dictionary<PatternKey, int>? dedupLookup,
        IReadOnlySet<int>? referencedPids,
        int maxPatterns,
        int? subtuneIndexForError,
        bool reserveEmptyForTripleSid)
    {
        var idMap = new Dictionary<int, int>(subPatterns.Count);
        for (int pid = 0; pid < subPatterns.Count; pid++)
        {
            if (referencedPids is not null && !referencedPids.Contains(pid))
                continue;
            var pat = subPatterns[pid];
            int effectiveMax = reserveEmptyForTripleSid
                && !DualSid.IsPatternEmpty(pat)
                && !targetPatterns.Any(DualSid.IsPatternEmpty)
                ? maxPatterns - 1
                : maxPatterns;
            int pooledId;
            if (dedupLookup is not null)
            {
                var key = new PatternKey(pat);
                if (!dedupLookup.TryGetValue(key, out pooledId))
                {
                    if (targetPatterns.Count >= effectiveMax)
                    {
                        string subSuffix = subtuneIndexForError.HasValue ? $" (subtune {subtuneIndexForError.Value + 1})" : "";
                        throw new InvalidOperationException($"Multi-subtune song exceeds the GoatTracker GTS5 limit of {effectiveMax} unique patterns{subSuffix}.");
                    }
                    pooledId = targetPatterns.Count;
                    targetPatterns.Add(pat);
                    dedupLookup[key] = pooledId;
                }
            }
            else
            {
                if (targetPatterns.Count >= effectiveMax)
                {
                    string subSuffix = subtuneIndexForError.HasValue ? $" (subtune {subtuneIndexForError.Value + 1})" : "";
                    throw new InvalidOperationException($"Song exceeds the GoatTracker GTS5 limit of {effectiveMax} unique patterns{subSuffix}.");
                }
                pooledId = targetPatterns.Count;
                targetPatterns.Add(pat);
            }
            idMap[pid] = pooledId;
        }
        return idMap;
    }

    private static List<byte[]> PoolAndRemapMutableOrders(
        IReadOnlyList<List<TrackerRow>> subPatterns,
        IReadOnlyList<MutableChannelOrderList> workingOrders,
        List<List<TrackerRow>> targetPatterns,
        Dictionary<PatternKey, int>? dedupLookup,
        IReadOnlySet<int>? referencedPids = null,
        int maxPatterns = Gt2Constants.MaxPatterns,
        int? subtuneIndexForError = null,
        bool reserveEmptyForTripleSid = false)
    {
        var idMap = PoolPatternSubset(
            subPatterns, targetPatterns, dedupLookup, referencedPids, maxPatterns, subtuneIndexForError, reserveEmptyForTripleSid);
        var remappedOrders = new List<byte[]>(workingOrders.Count);
        foreach (var ord in workingOrders)
            remappedOrders.Add(PatternOptimizer.EncodeMutableOrderlistBytes(ord, idMap));
        return remappedOrders;
    }

    private static List<byte[]> PoolAndRemapPatterns(
        IReadOnlyList<List<TrackerRow>> subPatterns,
        IReadOnlyList<byte[]> subOrders,
        List<List<TrackerRow>> targetPatterns,
        Dictionary<PatternKey, int>? dedupLookup,
        IReadOnlySet<int>? referencedPids = null,
        int maxPatterns = Gt2Constants.MaxPatterns,
        int? subtuneIndexForError = null,
        bool reserveEmptyForTripleSid = false)
    {
        var idMap = PoolPatternSubset(
            subPatterns, targetPatterns, dedupLookup, referencedPids, maxPatterns, subtuneIndexForError, reserveEmptyForTripleSid);
        var remappedOrders = new List<byte[]>(subOrders.Count);
        foreach (var ord in subOrders)
            remappedOrders.Add(RemapOrderlistBytes(ord, idMap));
        return remappedOrders;
    }

    private static byte[] RemapOrderlistBytes(byte[] rawOrder, IReadOnlyDictionary<int, int> idMap)
    {
        var remapped = (byte[])rawOrder.Clone();
        for (int i = 0; i < remapped.Length; i++)
        {
            byte b = remapped[i];
            if (b == 0xFF)
                break;
            if (b < 0xD0)
            {
                remapped[i] = idMap.TryGetValue(b, out int newPid)
                    ? (byte)newPid
                    : (byte)0;
            }
        }
        return remapped;
    }

    private sealed class PatternKey : IEquatable<PatternKey>
    {
        private readonly List<TrackerRow> _rows;
        private readonly int _hash;

        public PatternKey(List<TrackerRow> rows)
        {
            _rows = rows;
            var hc = new HashCode();
            hc.Add(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                hc.Add(r.Note);
                hc.Add(r.Inst);
                hc.Add(r.Cmd);
                hc.Add(r.Data);
            }
            _hash = hc.ToHashCode();
        }

        public bool Equals(PatternKey? other)
        {
            if (other is null || _hash != other._hash || _rows.Count != other._rows.Count)
                return false;
            for (int i = 0; i < _rows.Count; i++)
            {
                var a = _rows[i];
                var b = other._rows[i];
                if (a.Note != b.Note || a.Inst != b.Inst || a.Cmd != b.Cmd || a.Data != b.Data)
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => obj is PatternKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    private static QualityScoreReport ComputeQualityScoreFromOutput(PipelineRunOutput o, int numCh, int zxSize)
    {
        int totalRows = o.TotalRows;
        var percInstSet = new HashSet<int>(GmPrograms.PercussionTransientInsts) { 36, 37, 38, 48, 49 };
        int sidPercHits = 0;
        var sidMelPitches = new List<int>();
        var sidDurs = new HashSet<int>();
        var rowSounding = new int[totalRows];
        var rowPitches = new List<int>[totalRows];
        for (int r = 0; r < totalRows; r++) rowPitches[r] = [];

        for (int c = 0; c < numCh; c++)
        {
            int? curP = null;
            int curInst = 0;
            int curStart = 0;
            int? curMaxSoundRows = null;
            for (int r = 0; r < totalRows; r++)
            {
                var row = o.ChRows[c][r];
                if (row.Note is >= 0x60 and <= 0xBC)
                {
                    if (curP.HasValue && r > curStart) sidDurs.Add(r - curStart);
                    curP = (row.Note - 0x60) + 12;
                    if (row.Inst > 0) curInst = row.Inst;
                    curStart = r;
                    if (GmPrograms.UnpitchedPercInsts.Contains(curInst))
                        curMaxSoundRows = 2;
                    else if (GmPrograms.PercussionTransientInsts.Contains(curInst))
                        curMaxSoundRows = 6;
                    else if (o.UnprunedInstruments.FirstOrDefault(i => i.Id == curInst) is { } curInsObj)
                    {
                        int bs = curInsObj.BaseS;
                        curMaxSoundRows = bs <= 6 ? 6 + bs : null;
                    }
                    else
                        curMaxSoundRows = null;

                    if (percInstSet.Contains(curInst)) sidPercHits++;
                    if (!GmPrograms.UnpitchedPercInsts.Contains(curInst)) sidMelPitches.Add(curP.Value);
                }
                else if (row.Note == 0xBE)
                {
                    if (curP.HasValue && r > curStart) sidDurs.Add(r - curStart);
                    curP = null;
                }
                else if (curP.HasValue && curMaxSoundRows.HasValue && (r - curStart) >= curMaxSoundRows.Value)
                {
                    sidDurs.Add(r - curStart);
                    curP = null;
                }

                if (curP.HasValue)
                {
                    rowSounding[r]++;
                    if (!GmPrograms.UnpitchedPercInsts.Contains(curInst))
                        rowPitches[r].Add(curP.Value);
                }
            }
            if (curP.HasValue && totalRows > curStart) sidDurs.Add(totalRows - curStart);
        }

        int pitchSpan = sidMelPitches.Count > 0 ? sidMelPitches.Max() - sidMelPitches.Min() : 12;
        int uniquePitches = sidMelPitches.Count > 0 ? sidMelPitches.Distinct().Count() : 7;
        int uniqueDurs = sidDurs.Count > 0 ? sidDurs.Count : 1;
        int soundingRows = Math.Max(1, rowSounding.Count(x => x > 0));
        double pct3v = rowSounding.Count(x => x >= 3) / (double)soundingRows;
        double bassSopOverlap = Enumerable.Range(0, totalRows)
            .Count(r => rowPitches[r].Count >= 2 && (rowPitches[r].Max() - rowPitches[r].Min()) >= 12) / (double)soundingRows;
        int midiMelCnt = Math.Max(1, o.QuantizedEvents.Count(e => !GmPrograms.AllPercProgs.Contains(e.Prog)));
        double noteRetention = Math.Min(1.0, sidMelPitches.Count / (double)midiMelCnt);
        int totalNotes = Enumerable.Range(0, numCh)
            .Sum(c => o.ChRows[c].Count(row => row.Note is >= 0x60 and <= 0xBC));

        return ComputeQualityScore(
            o.EstSec, totalNotes, pct3v, bassSopOverlap, pitchSpan, uniquePitches, uniqueDurs,
            sidPercHits, noteRetention, zxSize);
    }

    private static (bool Ok, string SidPath, int BinSize, int ZxSize) SerializeAndRelocate(
        PipelineRunOutput o,
        string sngPath,
        string songTitle,
        string author,
        string copyright,
        int numSids,
        string sidModel,
        string[] chipModels,
        int multispeed,
        int sid2Addr,
        int? maxRamBytes,
        string? gt2RelocExplicit,
        string? zx02Explicit,
        bool commit,
        bool isNtsc,
        Action<string> log)
    {
        var sngBytes = DualSid.SerializeSng(
            songTitle, author, copyright,
            o.PrunedInstruments, o.Patterns, o.ChOrders, o.Tables,
            numSids: numSids, sidModel: sidModel, multispeed: multispeed, isNtsc: isNtsc);

        return RelocateSngBytes(
            sngBytes, sngPath, numSids, sidModel, chipModels, multispeed, sid2Addr,
            maxRamBytes, gt2RelocExplicit, zx02Explicit, commit, log, isNtsc: isNtsc);
    }

    private static string FormatRelocMissingWarn(int numSids) => numSids >= 2
        ? "  -> WARN: External GTUltra gt2reloc step failed or executable not found; .sid relocation skipped. Configure GTULTRA_RELOC or PATH."
        : "  -> WARN: External gt2reloc step failed or gt2reloc executable not found; .sng was still written. Configure path in Tools -> gt2reloc (or PATH / GT2RELOC).";

    internal static (bool Ok, string SidPath, int BinSize, int ZxSize) RelocateSngBytes(
        byte[] sngBytes,
        string sngPath,
        int numSids,
        string sidModel,
        string[] chipModels,
        int multispeed,
        int sid2Addr,
        int? maxRamBytes,
        string? gt2RelocExplicit,
        string? zx02Explicit,
        bool commit,
        Action<string> log,
        bool isNtsc = false,
        string? gtUltraRelocExplicit = null)
    {

        string outDir = Path.GetDirectoryName(Path.GetFullPath(sngPath)) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(outDir);
        string sidPath = Path.ChangeExtension(sngPath, ".sid");

        if (numSids >= 2)
        {
            var resDual = DualSid.RelocateDualSid(
                sngBytes, sngPath, sidPath,
                sidModel: sidModel, multispeed: multispeed, numSids: numSids, sid2Addr: sid2Addr,
                commit: commit, sidModels: chipModels, log: log,
                gtUltraRelocExplicit: gtUltraRelocExplicit, isNtsc: isNtsc, maxRamBytes: maxRamBytes);
            return (resDual.Ok, sidPath, resDual.BinSize, resDual.ZxSize);
        }

        if (commit)
            File.WriteAllBytes(sngPath, sngBytes);

        string gt2Reloc = ExternalTools.ResolveExecutable(gt2RelocExplicit, "GT2RELOC", "gt2reloc", MidiParser.Gt2RelocExe);
        string zx02 = ExternalTools.ResolveExecutable(zx02Explicit, "ZX02_EXE", "zx02", MidiParser.Zx02Exe);
        if (!File.Exists(gt2Reloc))
        {
            log("  -> WARN: gt2reloc executable not found; .sid relocation skipped (configure path in Tools -> gt2reloc, GT2RELOC, or PATH).");
            return (false, sidPath, 0, 0);
        }

        string uid = $"_t{(Environment.ProcessId & 0xFFFF):x4}_{Guid.NewGuid():N}"[..14];
        string tmpSngN = uid + ".sng";
        string tmpSidN = uid + ".sid";
        string tmpBinN = uid + ".bin";
        string tmpZxN = uid + ".zx02";
        string tmpSng = Path.Combine(outDir, tmpSngN);
        string tmpSid = Path.Combine(outDir, tmpSidN);
        string tmpBin = Path.Combine(outDir, tmpBinN);
        string tmpZx = Path.Combine(outDir, tmpZxN);
        string zx02Path = Path.ChangeExtension(sngPath, ".zx02");

        int binSize = 0;
        int zxSize = 0;
        try
        {
            File.WriteAllBytes(tmpSng, sngBytes);
            string msFlag = $"-S{multispeed}";
            var (rc1, err1) = ExternalTools.RunProcess(gt2Reloc, [tmpSngN, tmpBinN, "-W10", "-ZFE", "-D1", msFlag], outDir);
            if (rc1 != 0 || !File.Exists(tmpBin) || new FileInfo(tmpBin).Length == 0)
            {
                log($"  -> ERROR running gt2reloc (BIN -W10): {err1} (check Tools -> gt2reloc).");
                return (false, sidPath, 0, 0);
            }
            binSize = (int)new FileInfo(tmpBin).Length;

            bool shouldCommit = commit && (!maxRamBytes.HasValue || binSize <= maxRamBytes.Value);
            if (binSize <= 6138 && shouldCommit)
            {
                var (rcE8, _) = ExternalTools.RunProcess(gt2Reloc, [tmpSngN, tmpBinN, "-WE8", "-ZFE", "-D1", msFlag], outDir);
                if (rcE8 == 0 && File.Exists(tmpBin) && new FileInfo(tmpBin).Length > 0)
                {
                    binSize = (int)new FileInfo(tmpBin).Length;
                    if (File.Exists(zx02))
                    {
                        var (rcZx, _) = ExternalTools.RunProcess(zx02, ["-f", tmpBinN, tmpZxN], outDir);
                        if (rcZx == 0 && File.Exists(tmpZx))
                            zxSize = (int)new FileInfo(tmpZx).Length;
                    }
                }
            }

            if (shouldCommit)
            {
                string addrFlag = binSize > 6138 ? "-W10" : "-WE8";
                var (rcSid, errSid) = ExternalTools.RunProcess(gt2Reloc, [tmpSngN, tmpSidN, addrFlag, "-ZFE", "-D1", msFlag], outDir);
                if (rcSid != 0 || !File.Exists(tmpSid) || new FileInfo(tmpSid).Length == 0)
                {
                    log($"  -> ERROR running gt2reloc (SID {addrFlag}): {errSid} (check Tools -> gt2reloc); .sid not written.");
                    return (false, sidPath, 0, 0);
                }
                var sidBytes = File.ReadAllBytes(tmpSid);
                if (sidBytes.Length < Gt2Constants.PsidHeaderMinBytes)
                {
                    log($"  -> ERROR running gt2reloc (SID {addrFlag}): produced invalid/empty .sid ({sidBytes.Length} B); check Tools -> gt2reloc.");
                    return (false, sidPath, 0, 0);
                }
                bool isPsidOrRsid = (sidBytes[0] == (byte)'P' || sidBytes[0] == (byte)'R')
                    && sidBytes[1] == (byte)'S' && sidBytes[2] == (byte)'I' && sidBytes[3] == (byte)'D';
                if (!isPsidOrRsid)
                {
                    log($"  -> ERROR running gt2reloc (SID {addrFlag}): invalid PSID/RSID header; check Tools -> gt2reloc.");
                    return (false, sidPath, 0, 0);
                }
                sidBytes = DualSid.PatchPsidHeaderFlags(sidBytes, sidModel, numSids, sid2Addr, DualSid.DefaultSid3Address, chipModels, isNtsc);
                File.WriteAllBytes(sidPath, sidBytes);
                if (binSize <= 6138 && File.Exists(tmpZx))
                    File.Copy(tmpZx, zx02Path, overwrite: true);
            }
            return (commit ? shouldCommit : true, sidPath, binSize, zxSize);
        }
        finally
        {
            foreach (var p in new[] { tmpSng, tmpSid, tmpBin, tmpZx })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }
    }

    private static List<List<MidiNoteRaw>> ApplyTrackOverridesToRawTracks(
        List<List<MidiNoteRaw>> rawTracks,
        IReadOnlyList<TrackOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return rawTracks;

        var byIdx = overrides.ToDictionary(o => o.TrackIndex);
        var result = new List<List<MidiNoteRaw>>(rawTracks.Count);
        for (int ti = 0; ti < rawTracks.Count; ti++)
        {
            if (!byIdx.TryGetValue(ti, out var ov))
            {
                result.Add(rawTracks[ti]);
                continue;
            }
            if (!ov.Enabled)
            {
                result.Add([]);
                continue;
            }
            if (ov.ProgramOverride is { } prog)
            {
                int clamped = Math.Clamp(prog, 0, 127);
                result.Add(rawTracks[ti].Select(n => n with { Program = clamped }).ToList());
            }
            else
            {
                result.Add(rawTracks[ti]);
            }
        }
        return result;
    }

    internal static IReadOnlyList<StrophePlanEntry>? SanitizePlanForAccompanyMode(
        IReadOnlyList<StrophePlanEntry>? plan,
        AccompanimentMode mode)
    {
        if (mode != AccompanimentMode.Off || plan is not { Count: > 0 })
            return plan;

        // Explicit Accompany=Off disables generated accompaniment slots while preserving
        // Lead + original MIDI tracks (SourceTrackIndex != null) in the strophe plan.
        return plan.Select(sp =>
        {
            var clone = sp.Clone();
            foreach (var sl in clone.AccompanimentSlots)
            {
                if (sl.SourceTrackIndex is null)
                    sl.Muted = true;
            }
            return clone;
        }).ToList();
    }

    internal static void ApplyTrackRolesToQuantizedEvents(
        List<QuantizedEvent> events,
        IReadOnlyList<TrackOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return;

        var byIdx = overrides.ToDictionary(o => o.TrackIndex);
        foreach (var ev in events)
        {
            if (!byIdx.TryGetValue(ev.Trk, out var ov) || ov.Role == TrackRoleOverride.Auto)
                continue;

            switch (ov.Role)
            {
                case TrackRoleOverride.Lead:
                    ev.IsMelodyRole = true;
                    ev.IsBassRole = false;
                    ev.IsAccompaniment = false;
                    ev.PrefCh = 0;
                    break;
                case TrackRoleOverride.Bass:
                    ev.IsBassRole = true;
                    ev.IsMelodyRole = false;
                    ev.IsAccompaniment = true;
                    ev.PrefCh = 2;
                    break;
                case TrackRoleOverride.Accompaniment:
                    ev.IsAccompaniment = true;
                    ev.IsMelodyRole = false;
                    break;
                case TrackRoleOverride.Percussion:
                    ev.PrefCh = 1;
                    if (!GmPrograms.AllPercProgs.Contains(ev.Prog))
                    {
                        ev.Prog = GmPrograms.PercTimpani;
                        ev.Progs = [GmPrograms.PercTimpani];
                    }
                    break;
            }
        }
    }

    private static void CompactMinorSrChanges(List<List<TrackerRow>> chRows, List<InstrumentDef> insts, int quantStep)
    {
        var instById = new Dictionary<int, InstrumentDef>(insts.Count);
        foreach (var inst in insts)
            instById[inst.Id] = inst;
        int tol = quantStep <= 1 ? 1 : 3;
        int step = quantStep <= 1 ? 2 : 4;
        foreach (var ch in chRows)
        {
            int curIns = 1;
            for (int r = 0; r < ch.Count; r++)
            {
                var row = ch[r];
                if (row.Inst > 0) curIns = row.Inst;
                if (row.Cmd == 0x06 && instById.TryGetValue(curIns, out var ins))
                {
                    int sVal = (row.Data >> 4) & 0x0F;
                    int rVal = row.Data & 0x0F;
                    if (rVal == ins.BaseR && Math.Abs(ins.BaseS - sVal) <= tol)
                    {
                        row.Cmd = 0;
                        row.Data = 0;
                    }
                    else
                    {
                        int qS = Math.Max(sVal > 0 ? 1 : 0, Math.Min(ins.BaseS, ((sVal + (step / 2)) / step) * step));
                        if (qS >= ins.BaseS && rVal == ins.BaseR)
                        {
                            row.Cmd = 0;
                            row.Data = 0;
                        }
                        else
                        {
                            row.Data = (byte)((qS << 4) | rVal);
                        }
                    }
                    ch[r] = row;
                }
            }
        }
    }

    internal static IAutotuneHook? CreateEffectiveAutotuneHook(
        ConversionOptions opts,
        SidFontStack? sidFontStack,
        AudioRefMap? audioRefMap,
        Action<string>? log = null)
    {
        if (audioRefMap is not null)
        {
            return new RustAutotuneHook(
                opts.SoundFontPath,
                iterations: opts.AutotuneIterations,
                seed: (ulong)opts.AutotuneSeed,
                effort: opts.AutotuneEffort,
                sidFontStack: sidFontStack,
                audioRefMap: audioRefMap,
                autotuneAlways: opts.AutotuneAlways,
                trackOverrides: opts.TrackOverrides);
        }
        if (sidFontStack is not null && opts.AutotuneAlways)
        {
            return new RustAutotuneHook(
                opts.SoundFontPath,
                iterations: opts.AutotuneIterations,
                seed: (ulong)opts.AutotuneSeed,
                effort: opts.AutotuneEffort,
                sidFontStack: sidFontStack,
                autotuneAlways: true,
                trackOverrides: opts.TrackOverrides);
        }
        if (sidFontStack is not null)
        {
            IAutotuneHook? rustFallback = opts.Autotune
                ? new RustAutotuneHook(
                    opts.SoundFontPath,
                    iterations: opts.AutotuneIterations,
                    seed: (ulong)opts.AutotuneSeed,
                    effort: opts.AutotuneEffort)
                : null;
            return new SidFontAutotuneHook(sidFontStack, fallbackHook: rustFallback, log: log, trackOverrides: opts.TrackOverrides);
        }
        if (opts.Autotune)
        {
            return new RustAutotuneHook(
                opts.SoundFontPath,
                iterations: opts.AutotuneIterations,
                seed: (ulong)opts.AutotuneSeed,
                effort: opts.AutotuneEffort);
        }
        return null;
    }

    private sealed record PipelineRunOutput(
        List<QuantizedEvent> QuantizedEvents,
        int TotalRows,
        List<List<TrackerRow>> ChRows,
        List<InstrumentDef> UnprunedInstruments,
        List<InstrumentDef> PrunedInstruments,
        List<List<TrackerRow>> Patterns,
        List<byte[]> ChOrders,
        SongTables Tables,
        double EstSec,
        List<(int Row, double Tempo)> TempoLog,
        int OptPatternLen,
        double BestReuse
    );
}
