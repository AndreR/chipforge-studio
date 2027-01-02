using System.Diagnostics;
using System.Globalization;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// CLI wrapper for <see cref="SidFontBuilderService"/> and <c>sidfont-info</c> inspection.
/// </summary>
public static class SidFontBuildCommand
{
    private static readonly string[] AllowedRegisters = ["low", "mid", "high"];
    private static readonly string[] AllowedVelocities = ["soft", "mid", "hard"];

    public static int Run(string[] args)
    {
        SidFontBuildOptions? options = TryParseOptions(args, out int errorExitCode);
        if (options is null)
            return errorExitCode;

        var service = new SidFontBuilderService();
        var consoleSync = new Lock();
        var activeTimer = Stopwatch.StartNew();
        var activeInterval = TimeSpan.FromSeconds(15);

        service.OnLog += msg =>
        {
            lock (consoleSync)
                Console.WriteLine(msg);
        };
        service.OnProgress += snap =>
        {
            lock (consoleSync)
            {
                if (activeTimer.Elapsed >= activeInterval && snap.ActiveWorkers.Count > 0)
                {
                    string summary = string.Join(" ", snap.ActiveWorkers.Select(SidFontBuilderService.FormatActiveWorker));
                    Console.WriteLine($"Active({snap.ActiveWorkers.Count}): {summary}");
                    activeTimer.Restart();
                }
            }
        };

        SidFontBuildSummary result = service.RunAsync(options).GetAwaiter().GetResult();
        return result.Cancelled ? 1 : 0;
    }

    internal static SidFontBuildOptions? TryParseOptions(string[] args, out int errorExitCode)
    {
        errorExitCode = 0;
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "resume", "cross-sid", "same-chip-mv", "mv-only", "missing-1v", "compact", "improve", "legato", "reevaluate",
            "auto-trainer", "detect-ghost-hits", "dynamic-workers", "bucket-drain", "no-crosseval"
        });

        string? outPath = ap.GetString("out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("Error: --out <file.sidfont> is required.");
            errorExitCode = 1;
            return null;
        }

        string sf2Path = ap.GetString("sf2", GmBankCommand.DefaultSf2)!;
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path))
        {
            Console.Error.WriteLine(string.IsNullOrWhiteSpace(sf2Path)
                ? "Error: --sf2 <file.sf2> is required."
                : $"Error: SoundFont not found: '{sf2Path}'");
            errorExitCode = 1;
            return null;
        }

        string? profileArg = ap.GetString("profile");
        string? modelOpt = ap.GetString("model");
        string? msOpt = ap.GetString("multispeed");

        string modelNorm = string.Equals(modelOpt ?? "8580", "6581", StringComparison.OrdinalIgnoreCase) ? "6581" : "8580";
        int multispeed = msOpt is not null ? ap.GetInt("multispeed", 1) : 1;
        if (multispeed is not (1 or 2 or 4))
            throw new ArgumentException($"Invalid --multispeed '{multispeed}'. Expected 1|2|4.");

        if (!string.IsNullOrWhiteSpace(profileArg))
        {
            profileArg = profileArg.Trim().ToLowerInvariant();
            if (!SidFontManifest.IsValidProfileKey(profileArg))
                throw new ArgumentException($"Invalid --profile '{profileArg}'.");
            var (profChip, profMs) = SidFontManifest.ParseProfileKey(profileArg);
            if (profMs is not (1 or 2 or 4))
                throw new ArgumentException($"Invalid multispeed '{profMs}' in --profile '{profileArg}'. Expected 1|2|4.");
            if (modelOpt is not null && !string.Equals(modelNorm, profChip, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"Conflicting --model '{modelNorm}' and --profile '{profileArg}'.");
            if (msOpt is not null && multispeed != profMs)
                throw new ArgumentException($"Conflicting --multispeed '{multispeed}' and --profile '{profileArg}'.");
            modelNorm = string.Equals(profChip, "6581", StringComparison.OrdinalIgnoreCase) ? "6581" : "8580";
            multispeed = profMs;
        }

        string? effortArg = ap.GetString("effort");
        AutotuneEffort effort = effortArg is not null ? SearchOptionsPresets.Parse(effortArg) : AutotuneEffort.Normal;

        uint? sampleRateOverride = ap.GetString("rate") is not null
            ? (uint)Math.Max(8000, ap.GetInt("rate", 22050))
            : null;
        int? itersOverride = ap.GetString("iters") is not null
            ? Math.Max(1, ap.GetInt("iters", 400))
            : null;

        int workers = Math.Max(1, ap.GetInt("workers", 1));
        int restarts = ap.GetString("restarts") is not null
            ? Math.Max(1, ap.GetInt("restarts", 4))
            : SearchOptionsPresets.Get(effort).Options.Restarts;
        string intraMode = (ap.GetString("intra-threads", "auto")!).ToLowerInvariant();
        if (intraMode is not ("auto" or "0" or "1"))
            throw new ArgumentException($"Invalid --intra-threads '{intraMode}'. Expected auto|0|1.");

        bool reevaluate = ap.HasFlag("reevaluate");
        string? progsArg = ap.GetString("programs");
        string? drumsArg = ap.GetString("drums");
        string? drumKitsArg = ap.GetString("drum-kits");
        string? regsArg = ap.GetString("regs");
        string? dursArg = ap.GetString("durs");
        string? velsArg = ap.GetString("velocities");

        int[]? programs = reevaluate
            ? (progsArg is not null ? ParsePrograms(progsArg) : null)
            : ParsePrograms(progsArg ?? "all");
        int[]? drumNotes = reevaluate
            ? (drumsArg is not null ? ParseDrums(drumsArg) : null)
            : ParseDrums(drumsArg ?? "all");
        int[]? drumKits = drumKitsArg is not null ? ParseIntRangeList(drumKitsArg.Trim(), 0, 127, "drum-kits", "drum kit") : null;

        bool includeMelodic = programs is not null ? programs.Length > 0 : (!reevaluate || drumsArg is null);
        bool includeDrums = drumNotes is not null ? drumNotes.Length > 0 : (reevaluate && progsArg is null);

        string[]? regs = (!reevaluate || regsArg is not null)
            ? ParseEnumList(regsArg ?? "low,mid,high", AllowedRegisters, "regs")
            : null;
        string[]? durs = (!reevaluate || dursArg is not null)
            ? SidFontDurationSpecs.Parse(dursArg ?? "short,long")
            : null;
        string[]? vels = (!reevaluate || velsArg is not null)
            ? ParseEnumList(velsArg ?? "mid", AllowedVelocities, "velocities")
            : null;

        string? explicitCoverage = ap.GetString("coverage");
        string? combosJsonPath = ap.GetString("combos-json");
        List<SidFontComboSpec>? combos = null;
        if (!string.IsNullOrWhiteSpace(combosJsonPath))
        {
            if (!File.Exists(combosJsonPath))
                throw new FileNotFoundException($"Combos JSON not found: {combosJsonPath}", combosJsonPath);
            combos = System.Text.Json.JsonSerializer.Deserialize<List<SidFontComboSpec>>(
                File.ReadAllText(combosJsonPath),
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        string? combosArg = ap.GetString("combos");
        IReadOnlyList<string>? comboIds = null;
        bool includeCombos;
        if (!string.IsNullOrWhiteSpace(combosArg))
        {
            string trimmedCombos = combosArg.Trim();
            if (string.Equals(trimmedCombos, "none", StringComparison.OrdinalIgnoreCase))
            {
                includeCombos = false;
            }
            else if (string.Equals(trimmedCombos, "all", StringComparison.OrdinalIgnoreCase))
            {
                includeCombos = true;
            }
            else
            {
                comboIds = trimmedCombos
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                includeCombos = comboIds.Count > 0;
            }
        }
        else
        {
            includeCombos = string.IsNullOrWhiteSpace(combosJsonPath) && progsArg is null && drumsArg is null;
        }

        string seedModeArg = (ap.GetString("seed-mode", "best")!).ToLowerInvariant();
        if (seedModeArg is not ("mapped" or "best" or "both"))
            throw new ArgumentException($"Invalid --seed-mode '{seedModeArg}'. Expected mapped|best|both.");

        string? coveragePath = explicitCoverage ?? GmBankCommand.DefaultCoverageCsv;
        bool autoTrainer = ap.HasFlag("auto-trainer");
        bool improve = ap.HasFlag("improve") || ap.GetString("improve-above") is not null || autoTrainer;
        float improveAbove = ap.GetString("improve-above") is not null
            ? (float)Math.Max(0.0, ap.GetDouble("improve-above", 0.0))
            : 0f;
        float deviationMin = ap.GetString("deviation-min") is not null
            ? (float)Math.Max(0.0, ap.GetDouble("deviation-min", 0.0))
            : 0f;
        int deviationMetric = ParseDeviationMetric(ap.GetString("deviation-metric"));
        float targetLoss = ap.GetString("target-loss") is not null
            ? (float)Math.Max(0.0, ap.GetDouble("target-loss", 0.0))
            : 0f;
        bool dynamicWorkers = ap.HasFlag("dynamic-workers");
        int maxDynamicWorkers = ap.GetString("max-dynamic-workers") is not null
            ? Math.Clamp(ap.GetInt("max-dynamic-workers", workers), Math.Max(1, workers), 64)
            : Math.Clamp(Environment.ProcessorCount, Math.Max(4, workers), 32);
        int maxRestarts = Math.Max(0, ap.GetInt("max-restarts", 0));
        bool onlyMissing1v = ap.HasFlag("missing-1v");
        bool onlyMv = ap.HasFlag("mv-only");
        if (onlyMissing1v && onlyMv)
            throw new ArgumentException("Options --missing-1v and --mv-only cannot be combined.");
        bool resume = ap.HasFlag("resume") || improve || reevaluate || onlyMissing1v;

        bool useNeuralSeeds = ParseBoolOption(ap.GetString("use-neural-seeds"), "use-neural-seeds", defaultValue: true);

        var options = new SidFontBuildOptions
        {
            Sf2Path = sf2Path,
            OutputPath = outPath,
            Profile = profileArg,
            Programs = programs,
            IncludeMelodic = includeMelodic,
            Drums = drumNotes,
            DrumKits = drumKits,
            IncludeDrums = includeDrums,
            IncludeCombos = includeCombos,
            Combos = combos,
            ComboIds = comboIds,
            Registers = regs ?? SidFontBuildOptions.DefaultRegisters,
            Durations = durs ?? SidFontBuildOptions.DefaultDurations,
            Velocities = vels ?? SidFontBuildOptions.DefaultVelocities,
            Legato = ap.HasFlag("legato"),
            Reevaluate = reevaluate,
            Effort = effort,
            IterationsOverride = itersOverride,
            SampleRateOverride = sampleRateOverride,
            Restarts = restarts,
            MaxRestarts = maxRestarts,
            CrossSid = ap.HasFlag("cross-sid"),
            SameChipMultiVoice = ap.HasFlag("same-chip-mv"),
            OnlyMultiVoiceCandidates = ap.HasFlag("mv-only"),
            OnlyMissing1v = onlyMissing1v,
            Compact = ap.HasFlag("compact"),
            DetectMelodicGhostHits = ap.HasFlag("detect-ghost-hits"),
            Improve = improve,
            ImproveAbove = improveAbove,
            DeviationMin = deviationMin,
            DeviationMetric = deviationMetric,
            AutoTrainer = autoTrainer,
            TargetLoss = targetLoss,
            Resume = resume,
            Workers = workers,
            DynamicWorkers = dynamicWorkers,
            MaxDynamicWorkers = maxDynamicWorkers,
            IntraThreadsMode = intraMode,
            SeedMode = seedModeArg,
            CoverageCsvPath = coveragePath,
            RequireCoverageCsv = explicitCoverage is not null,
            ProgressJsonPath = ap.GetString("progress-json"),
            IncludeVisuals = true,
            PackId = ap.GetString("id"),
            PackName = ap.GetString("name"),
            PackAuthor = ap.GetString("author"),
            PackDescription = ap.GetString("description"),
            PackLicense = ap.GetString("license"),
            LimitMinutes = ap.GetDouble("limit-minutes", 0.0),
            BucketDrainOnly = ap.HasFlag("bucket-drain"),
            UseNeuralSeeds = useNeuralSeeds,
            NoCrossEval = ap.HasFlag("no-crosseval"),
        };

        if (modelOpt is not null || profileArg is not null)
            options = options with { Chip = modelNorm };
        if (msOpt is not null || profileArg is not null)
            options = options with { Multispeed = multispeed };

        return options;
    }

    public static int RunInfo(string[] args)
    {
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "json" });
        string? path = ap.Positional.FirstOrDefault() ?? ap.GetString("in") ?? ap.GetString("file");
        if (string.IsNullOrWhiteSpace(path))
        {
            Console.Error.WriteLine("Error: <file.sidfont> is required.");
            return 1;
        }
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"Error: File not found: '{path}'");
            return 1;
        }

        bool asJson = ap.HasFlag("json");
        string? profile = ap.GetString("profile");
        float minCorr = (float)ap.GetDouble("min-corr", 0.85);
        float maxDb = (float)ap.GetDouble("max-db", 12.0);

        var sw = Stopwatch.StartNew();
        SidFontFile file = SidFontArchive.Load(path, profile: profile, loadAllProfiles: profile is null);
        sw.Stop();

        var m = file.Manifest;
        var cov = m.Coverage ?? SidFontArchive.ComputeCoverage(file.Bank.Entries);
        long sizeBytes = new FileInfo(path).Length;

        int totalCells = file.Bank.Entries.Sum(e => e.Cells.Count);
        int totalTiers = file.Bank.Entries.Sum(e => e.Cells.Sum(c => c.Tiers.Count));

        var bestTierDeltas = file.Bank.Entries
            .SelectMany(e => e.Cells)
            .Select(c => c.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).OrderBy(SidFontQualityGate.ComputeCompositeScore).ThenBy(t => t.Loss).FirstOrDefault())
            .Where(t => t is not null && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
            .ToList();

        float? medDb = null;
        float? medCorr = null;
        if (bestTierDeltas.Count > 0)
        {
            var sortedDb = bestTierDeltas.Select(t => t!.SpecDeltaDb!.Value).OrderBy(v => v).ToList();
            var sortedCorr = bestTierDeltas.Select(t => t!.SpecCorr2D!.Value).OrderBy(v => v).ToList();
            medDb = sortedDb[sortedDb.Count / 2];
            medCorr = sortedCorr[sortedCorr.Count / 2];
        }

        if (asJson)
        {
            var outliers = new List<object>();
            var failProgs = new SortedSet<int>();
            var failDrums = new SortedSet<int>();

            foreach (var entry in file.Bank.Entries)
            {
                var entryBest = entry.Cells
                    .Select(c => c.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).OrderBy(SidFontQualityGate.ComputeCompositeScore).ThenBy(t => t.Loss).FirstOrDefault())
                    .Where(t => t is not null && t.SpecDeltaDb.HasValue && t.SpecCorr2D.HasValue)
                    .ToList();
                if (entryBest.Count == 0)
                    continue;

                var eDb = entryBest.Select(t => t!.SpecDeltaDb!.Value).OrderBy(v => v).ToList();
                var eCorr = entryBest.Select(t => t!.SpecCorr2D!.Value).OrderBy(v => v).ToList();
                var eLoss = entryBest.Select(t => t!.Loss).OrderBy(v => v).ToList();
                float entryMedDb = eDb[eDb.Count / 2];
                float entryMedCorr = eCorr[eCorr.Count / 2];
                float entryMedLoss = eLoss[eLoss.Count / 2];

                if (entryMedCorr < minCorr || entryMedDb > maxDb)
                {
                    if (entry.GmProgram is int prog) failProgs.Add(prog);
                    if (entry.GmPercNote is int drum) failDrums.Add(drum);
                    outliers.Add(new
                    {
                        id = entry.Id,
                        name = entry.Name,
                        gmProgram = entry.GmProgram,
                        gmPercNote = entry.GmPercNote,
                        medianSpecCorr2D = Math.Round(entryMedCorr, 4),
                        medianSpecDeltaDb = Math.Round(entryMedDb, 2),
                        medianLoss = Math.Round(entryMedLoss, 4),
                    });
                }
            }

            var payload = new
            {
                file = Path.GetFileName(path),
                activeProfile = file.ResolveActiveProfile(),
                profiles = m.Profiles,
                multispeed = m.Multispeed,
                chip = m.PrimaryChip.ToString(),
                lossVersion = m.Engine?.LossVersion,
                sourceSf2 = m.SourceSf2?.FileName,
                melodicEntries = cov.MelodicEntries,
                percussionEntries = cov.PercussionEntries,
                customEntries = cov.CustomEntries,
                entries = file.Bank.Entries.Count,
                cells = totalCells,
                tiers = totalTiers,
                visuals = file.Visuals.Count,
                medianLoss1v = cov.MedianLoss1v.HasValue ? Math.Round(cov.MedianLoss1v.Value, 4) : (double?)null,
                medianLossBest = cov.MedianLossBest.HasValue ? Math.Round(cov.MedianLossBest.Value, 4) : (double?)null,
                medianSpecDeltaDb = medDb.HasValue ? Math.Round(medDb.Value, 2) : (double?)null,
                medianSpecCorr2D = medCorr.HasValue ? Math.Round(medCorr.Value, 4) : (double?)null,
                trainerPrograms = string.Join(",", failProgs),
                trainerDrums = string.Join(",", failDrums),
                outliers,
            };
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.WriteLine($"SidFont Info: {Path.GetFileName(path)} ({sizeBytes:N0} bytes, loaded in {sw.Elapsed.TotalMilliseconds:F1} ms)");
        Console.WriteLine($"  ID / Name     : {m.Id} | {m.Name}");
        Console.WriteLine($"  Author / Ver  : {m.Author} | v{m.Version} (format v{m.FormatVersion})");
        Console.WriteLine($"  Chip / Speed  : MOS {m.PrimaryChip} | {m.Multispeed}x (active={file.ResolveActiveProfile()})");
        if (m.Profiles.Count > 0)
            Console.WriteLine($"  Pack Profiles : {string.Join(", ", m.Profiles)} (default={m.DefaultProfile ?? file.ResolveActiveProfile()})");
        if (m.SupportedChipProfiles.Count > 0)
            Console.WriteLine($"  Chip Configs  : {string.Join(", ", m.SupportedChipProfiles.Select(p => "[" + string.Join("+", p) + "]"))}");
        if (m.Engine is { } eng)
            Console.WriteLine($"  Engine        : DSP v{eng.DspVersion}, loss={eng.LossVersion}, effort={eng.Effort}, rate={eng.SampleRate}Hz, aa={eng.AaDecimation}");
        if (m.SourceSf2 is { } sf2)
            Console.WriteLine($"  Source SF2    : {sf2.FileName} ({sf2.SizeBytes:N0} bytes)");
        Console.WriteLine($"  Updated UTC   : {m.UpdatedUtc}");
        Console.WriteLine($"  Coverage      : melodic={cov.MelodicEntries}, percussion={cov.PercussionEntries}, custom={cov.CustomEntries}, entries={file.Bank.Entries.Count}, cells={totalCells}, tiers={totalTiers}, visuals={file.Visuals.Count}");
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "  Median Loss   : 1v={0}, best={1}",
            cov.MedianLoss1v.HasValue ? cov.MedianLoss1v.Value.ToString("F4", CultureInfo.InvariantCulture) : "n/a",
            cov.MedianLossBest.HasValue ? cov.MedianLossBest.Value.ToString("F4", CultureInfo.InvariantCulture) : "n/a"));

        if (medDb.HasValue && medCorr.HasValue)
        {
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  Median SpecΔ  : Δ={0:F2} dB, 2D-Corr={1:F1}% ({2} cells)",
                medDb.Value, medCorr.Value * 100f, bestTierDeltas.Count));
        }

        var catCounts = file.Bank.Entries
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Category) ? SidFontCategories.User : e.Category)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"{g.Key}={g.Count()}");
        Console.WriteLine($"  Categories    : {string.Join(", ", catCounts)}");

        var tierCounts = file.Bank.Entries
            .SelectMany(e => e.Cells)
            .SelectMany(c => c.Tiers)
            .GroupBy(t => t.Kind)
            .OrderBy(g => SidFontTierKinds.GetOrderRank(g.Key))
            .Select(g => $"{g.Key}={g.Count()}");
        if (totalTiers > 0)
            Console.WriteLine($"  Tier Kinds    : {string.Join(", ", tierCounts)}");

        return 0;
    }

    public static int RunRefreshVisuals(string[] args)
    {
        if (args.Length == 0)
            throw new ArgumentException("Usage: sidfont-refresh-visuals <file.sidfont>");

        string path = Path.GetFullPath(args[0]);
        if (!File.Exists(path))
            throw new FileNotFoundException($"SidFont archive not found: '{path}'", path);

        SidFontFile file = SidFontArchive.Load(path, loadAllProfiles: true);
        var refreshedVisuals = file.Visuals.Select(v => v.Clone()).ToList();
        var refreshedIds = new HashSet<int>();
        int updated = 0;

        foreach (var (profileKey, bank) in file.GetAllProfileBanksSnapshot())
        {
            int ms = Math.Max(1, SidFontManifest.ParseProfileKey(profileKey).Multispeed);
            foreach (var entry in bank.Entries)
            {
                foreach (var cell in entry.Cells)
                {
                    if (cell.VisualId is not int vi || vi < 0 || vi >= refreshedVisuals.Count || !refreshedIds.Add(vi))
                        continue;
                    var best = cell.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).OrderBy(SidFontQualityGate.ComputeCompositeScore).ThenBy(t => t.Loss).FirstOrDefault();
                    if (best is null || best.Layers.Count == 0)
                        continue;

                    int pitch = entry.GmPercNote ?? 60;
                    float gateSec = entry.GmPercNote.HasValue ? 0.14f : 0.70f;
                    var (_, vis) = SidFontRenderer.RenderTierMonoAndVisual(
                        best, pitch, gateSec, 0.85f, ms, SidFontRenderer.DefaultSampleRate, aaDecimation: true);
                    refreshedVisuals[vi] = vis;
                    updated++;
                }
            }
        }

        var updatedFile = new SidFontFile
        {
            Manifest = file.Manifest with { UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) },
            Bank = file.Bank,
            Visuals = refreshedVisuals,
            ActiveProfile = file.ResolveActiveProfile(),
            ProfileBanks = file.GetAllProfileBanksSnapshot(),
        };
        SidFontArchive.Save(path, updatedFile);
        Console.WriteLine($"[sidfont-refresh-visuals] Refreshed {updated}/{refreshedVisuals.Count} visuals to SDFV v{SidFontVisuals.FormatVersion} ({SidFontVisualRecord.ErbTimeFrames}x{SidFontVisualRecord.ErbBands}) in {Path.GetFileName(path)}");
        return 0;
    }

    private static int[] ParsePrograms(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return [];
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(0, 128).ToArray();

        return ParseIntRangeList(trimmed, 0, 127, "programs", "GM program");
    }

    private static int[] ParseDrums(string raw)
    {
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase))
            return [];
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
            return Enumerable.Range(SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote - SidFontGmCatalog.MinPercNote + 1).ToArray();

        return ParseIntRangeList(trimmed, SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote, "drums", "GM percussion note");
    }

    private static int[] ParseIntRangeList(string raw, int minVal, int maxVal, string optName, string label)
    {
        var list = new List<int>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0 && dash < part.Length - 1)
            {
                string loStr = part[..dash].Trim();
                string hiStr = part[(dash + 1)..].Trim();
                if (!int.TryParse(loStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lo)
                    || !int.TryParse(hiStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hi)
                    || lo < minVal || hi > maxVal || lo > hi)
                {
                    throw new ArgumentException($"Invalid {label} range '{part}' in --{optName} (expected {minVal}..{maxVal}, e.g. {minVal}-{Math.Min(maxVal, minVal + 15)}).");
                }
                for (int v = lo; v <= hi; v++)
                {
                    if (!list.Contains(v))
                        list.Add(v);
                }
            }
            else
            {
                if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < minVal || v > maxVal)
                    throw new ArgumentException($"Invalid {label} '{part}' in --{optName} (expected {minVal}..{maxVal}, 'all', or 'none').");
                if (!list.Contains(v))
                    list.Add(v);
            }
        }
        return [.. list];
    }

    private static string[] ParseEnumList(string raw, IEnumerable<string> allowed, string optName)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string norm = part.ToLowerInvariant();
            if (!allowedSet.Contains(norm))
                throw new ArgumentException($"Invalid value '{part}' in --{optName}. Allowed: {string.Join(", ", allowedSet)}");
            if (!list.Contains(norm))
                list.Add(norm);
        }
        if (list.Count == 0)
            throw new ArgumentException($"--{optName} must not be empty.");
        return [.. list];
    }

    private static int ParseDeviationMetric(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return SidFontDeviationHelper.MetricMax;

        return raw.Trim().ToLowerInvariant() switch
        {
            "0" or "max" => SidFontDeviationHelper.MetricMax,
            "1" or "alias" => SidFontDeviationHelper.MetricAliasOnly,
            "2" or "outlier" => SidFontDeviationHelper.MetricOutlierOnly,
            _ => throw new ArgumentException($"Invalid --deviation-metric '{raw}'. Expected max|alias|outlier (or 0|1|2)."),
        };
    }

    private static bool ParseBoolOption(string? raw, string optName, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => throw new ArgumentException($"Invalid boolean value '{raw}' for --{optName}. Expected true|false."),
        };
    }

    public static int RunDiscover(string[] args)
    {
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "evaluate-only" });
        string? outPath = ap.GetString("out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("Error: --out <file.sidfont> is required.");
            return 1;
        }
        string sf2Path = ap.GetString("sf2", GmBankCommand.DefaultSf2)!;
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path))
        {
            Console.Error.WriteLine($"Error: SoundFont not found: '{sf2Path}'");
            return 1;
        }
        string modelNorm = string.Equals(ap.GetString("model", "8580"), "6581", StringComparison.OrdinalIgnoreCase) ? "6581" : "8580";
        int multispeed = ap.GetInt("multispeed", 1);
        if (multispeed is not (1 or 2 or 4))
            throw new ArgumentException($"Invalid --multispeed '{multispeed}'. Expected 1|2|4.");

        uint? sampleRateOverride = ap.GetString("rate") is not null
            ? (uint)Math.Max(8000, ap.GetInt("rate", 24000))
            : null;
        int rawPatches = ap.GetInt("patches", 131072);
        int patchesPerReg = rawPatches <= 0 ? 0 : Math.Max(1024, rawPatches);
        int rawTarget = ap.GetInt("bucket-target", 128);
        int rawCap = ap.GetInt("bucket-cap", Math.Max(128, rawTarget));
        int capacity = Math.Clamp(rawCap, 4, 256);
        int targetPerBucket = Math.Clamp(rawTarget, 1, capacity);
        float threshold = (float)ap.GetDouble("threshold", 8.0);
        double limitMin = ap.GetDouble("limit-minutes", 0.0);
        string? discoverEffortArg = ap.GetString("effort");
        AutotuneEffort discoverEffort = discoverEffortArg is not null ? SearchOptionsPresets.Parse(discoverEffortArg) : AutotuneEffort.Studio;
        bool evaluateOnly = ap.HasFlag("evaluate-only");

        int[] progs = ParsePrograms(ap.GetString("programs") ?? "all");
        int[] drumNotes = ParseDrums(ap.GetString("drums") ?? "all");
        string[] regs = ParseEnumList(ap.GetString("regs") ?? "low,mid,high", AllowedRegisters, "regs");
        string[] durs = SidFontDurationSpecs.Parse(ap.GetString("durs") ?? "short,long");
        string[] vels = ParseEnumList(ap.GetString("velocities") ?? "mid", AllowedVelocities, "velocities");

        using var svc = new SidFontBuilderService();
        svc.DiscoverProgress += p =>
        {
            Console.WriteLine(
                $"[discover {p.ElapsedSec:F1}s | {p.CurrentRegister}] full={p.Stats.BucketsFull}/{p.Stats.TotalTargetBuckets} " +
                $"any={p.Stats.BucketsWithAny} hits={p.Stats.TotalActiveHits} consumed8B={p.Stats.ConsumedHashCount} " +
                $"({p.PatchesPerSec:F0} patches/s)");
        };

        var summary = svc.RunAsync(new SidFontBuildOptions
        {
            OutputPath = outPath,
            Sf2Path = sf2Path,
            Chip = modelNorm,
            Multispeed = multispeed,
            SampleRateOverride = sampleRateOverride,
            Programs = progs,
            IncludeMelodic = progs.Length > 0,
            Drums = drumNotes,
            IncludeDrums = drumNotes.Length > 0,
            Registers = regs,
            Durations = durs,
            Velocities = vels,
            Discover = true,
            DiscoverPatchesPerRegister = patchesPerReg,
            DiscoverBucketCapacity = capacity,
            DiscoverBucketTarget = targetPerBucket,
            DiscoverScoreThreshold = threshold,
            DiscoverEvaluateOnly = evaluateOnly,
            Effort = discoverEffort,
            LimitMinutes = limitMin,
        }).GetAwaiter().GetResult();

        Console.WriteLine($"Discover finished in {summary.ElapsedSec:F1}s -> {SidFontBucketStore.GetDefaultBucketPath(outPath)}");
        return summary.Cancelled ? 1 : 0;
    }
}
