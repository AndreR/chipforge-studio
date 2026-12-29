using System.Globalization;
using System.Text.RegularExpressions;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

public static class HvscExtractCommand
{
    private static readonly (string RelDir, string ComposerLabel)[] CuratedComposers =
    [
        (@"H\Hubbard_Rob", "Rob Hubbard"),
        (@"G\Galway_Martin", "Martin Galway"),
        (@"T\Tel_Jeroen", "Jeroen Tel"),
        (@"H\Huelsbeck_Chris", "Chris Huelsbeck"),
        (@"L\Laxity", "Laxity"),
        (@"D\Daglish_Ben", "Ben Daglish"),
        (@"F\Follin_Tim", "Tim Follin"),
        (@"B\Bjerregaard_Johannes", "Johannes Bjerregaard"),
        (@"O\Ouwehand_Reyn", "Reyn Ouwehand"),
        (@"L\LMan", "LMan"),
        (@"L\Linus", "Linus"),
        (@"D\Drax", "Drax"),
    ];

    public static int Run(string[] args)
    {
        var ap = ArgParser.Parse(args);
        string outPath = ap.GetString("out") ?? @"sidfonts\HVSC_Classics_8580_1x.sidfont"; // local output; unpack to sidfonts-src/ to version
        string hvscDir = ap.GetString("hvsc-dir") ?? @"C:\C64\C64Music\MUSICIANS";
        string gt2Dir = ap.GetString("gt2-dir") ?? @"C:\C64\goattracker2";
        int maxSidsPerComposer = Math.Clamp(ap.GetInt("max-sids", 32), 1, 100);
        int maxInstruments = Math.Clamp(ap.GetInt("max-instruments", 200), 10, 1000);
        SidChipModel sidModel = OptionEnumExtensions.ParseSidChipModel(ap.GetString("model", "8580"));
        string model = sidModel.ToCliString();
        bool is6581 = DualSid.Is6581(sidModel);

        const uint sampleRate = 48000;
        var entries = new List<SidFontEntry>();
        var visuals = new List<SidFontVisualRecord>();
        var bestByCanonical = new Dictionary<string, (int Score, string Composer, ExtractedCandidate Cand, string SongTitle)>(StringComparer.Ordinal);
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenDisplayNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Console.WriteLine($"[hvsc-extract] Out={outPath} | Chip=MOS {model} | MaxPerComposer={maxSidsPerComposer} | MaxTotal={maxInstruments}");

        // 1. Import GoatTracker 2 .ins and .sng presets if present (capped so HVSC classics get full space)
        if (Directory.Exists(gt2Dir))
        {
            ImportGt2Directory(gt2Dir, model, is6581, sampleRate, Math.Min(35, maxInstruments / 5), entries, visuals, seenSignatures, seenIds, seenDisplayNames);
        }

        // 2. Trace curated HVSC .sid files across full composer discography and score for creativity & diversity
        if (Directory.Exists(hvscDir) && entries.Count < maxInstruments)
        {
            var tracer = new PsidRegisterTracer();
            foreach (var (relDir, composerLabel) in CuratedComposers)
            {
                string compDir = Path.Combine(hvscDir, relDir);
                if (!Directory.Exists(compDir))
                    continue;

                var allSids = Directory.GetFiles(compDir, "*.sid", SearchOption.AllDirectories)
                    .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (allSids.Count == 0)
                    continue;

                var sidFiles = new List<string>(Math.Min(maxSidsPerComposer, allSids.Count));
                if (allSids.Count <= maxSidsPerComposer)
                {
                    sidFiles.AddRange(allSids);
                }
                else
                {
                    for (int i = 0; i < maxSidsPerComposer; i++)
                    {
                        int idx = (int)((long)i * allSids.Count / maxSidsPerComposer);
                        sidFiles.Add(allSids[idx]);
                    }
                }

                int composerCands = 0;
                foreach (string sidPath in sidFiles)
                {
                    byte[] data;
                    try { data = File.ReadAllBytes(sidPath); }
                    catch { continue; }

                    if (!PsidRegisterTracer.TryParse(data, out var hdr, out _, out _))
                        continue;

                    int subtune = Math.Max(0, hdr.StartSong - 1);
                    List<byte[]> frames;
                    try { frames = tracer.TraceSongFrames(data, subtune, 1800); }
                    catch { continue; }
                    if (frames.Count < 16)
                        continue;

                    string songTitle = CleanName(!string.IsNullOrWhiteSpace(hdr.Name) ? hdr.Name : Path.GetFileNameWithoutExtension(sidPath));
                    for (int voice = 0; voice < 3; voice++)
                    {
                        foreach (var cand in ExtractVoiceCandidates(frames, voice, hdr.IsNtsc))
                        {
                            if (!bestByCanonical.TryGetValue(cand.Signature, out var cur) || cand.CreativityScore > cur.Score)
                            {
                                bestByCanonical[cand.Signature] = (cand.CreativityScore, composerLabel, cand, songTitle);
                                composerCands++;
                            }
                        }
                    }
                }
                Console.WriteLine($"  {composerLabel,-22} -> scanned {sidFiles.Count,2} SIDs, unique pool={composerCands}");
            }

            int remaining = maxInstruments - entries.Count;
            var ranked = bestByCanonical.Values
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Composer, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.SongTitle, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var countByComposer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var countBySong = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int maxPerComposer = Math.Max(12, (remaining / CuratedComposers.Length) + 4);

            foreach (int pass in new[] { 0, 1 })
            {
                foreach (var item in ranked)
                {
                    if (entries.Count >= maxInstruments)
                        break;
                    if (seenSignatures.Contains(item.Cand.Signature))
                        continue;

                    countByComposer.TryGetValue(item.Composer, out int compCnt);
                    string songKey = $"{item.Composer}|{item.SongTitle}";
                    countBySong.TryGetValue(songKey, out int songCnt);
                    if (pass == 0 && (compCnt >= maxPerComposer || songCnt >= 2))
                        continue;

                    var cg = item.Cand.Genome;
                    var cf = item.Cand.Filter;
                    var layer = SidFontLayer.FromNative(in cg, in cf, model);
                    var tier = new SidFontTier
                    {
                        Kind = cf.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = [model],
                        NeedsFilter = cf.FiltEnabled != 0,
                        Loss = 0.25f,
                        LoudnessDb = 0f,
                        TableCost = layer.ComputeTableCost(),
                        Layers = [layer],
                    };
                    if (!TryRenderTierAndValidate(tier, item.Cand.Category, item.Cand.ProbePitch, sampleRate, out var visRec, out float gainDb))
                        continue;

                    seenSignatures.Add(item.Cand.Signature);
                    int visId = visuals.Count;
                    visuals.Add(visRec);

                    string baseId = Slug($"hvsc:{item.Composer}_{item.SongTitle}_{item.Cand.RoleTag}");
                    string entryId = MakeUniqueId(baseId, seenIds);
                    string baseDisplay = $"{item.Composer}: {item.SongTitle} ({item.Cand.RoleLabel})";
                    string displayName = MakeUniqueDisplayName(baseDisplay, seenDisplayNames);

                    tier = tier with { LoudnessDb = gainDb };
                    var cell = new SidFontCell
                    {
                        Register = item.Cand.Register,
                        Duration = "any",
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        LoudnessDb = gainDb,
                        VisualId = visId,
                        TotalRestarts = 0,
                        Effort = "extracted",
                        Tiers = [tier],
                    };

                    entries.Add(new SidFontEntry
                    {
                        Id = entryId,
                        Name = displayName,
                        Category = item.Cand.Category,
                        Tags = ["hvsc", Slug(item.Composer), item.Cand.RoleTag],
                        PreviewPattern = item.Cand.Category == "Bass" ? "bass_octave" : (item.Cand.IsArp ? "chord_arp" : "lead_phrase"),
                        Cells = [cell],
                        UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    });

                    countByComposer[item.Composer] = compCnt + 1;
                    countBySong[songKey] = songCnt + 1;
                }
            }
        }

        var sortedEntries = entries
            .OrderBy(e => e.Category, StringComparer.Ordinal)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var manifest = new SidFontManifest
        {
            FormatVersion = SidFontArchive.FormatVersion,
            Id = $"hvsc_classics_{model}_1x",
            Name = $"HVSC Classics & GT2 Collection (MOS {model}, 1x)",
            Author = "ChipForge HVSC Extractor",
            Description = "Curated classic C64 SID instruments extracted from HVSC SID register traces and GoatTracker 2 presets.",
            License = "Community / HVSC",
            PrimaryChip = model,
            Multispeed = 1,
            SupportedChipProfiles = [[model]],
            CreatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Coverage = SidFontArchive.ComputeCoverage(sortedEntries),
        };

        string? parentDir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        SidFontArchive.Save(outPath, new SidFontFile
        {
            Manifest = manifest,
            Bank = new SidFontBank { Entries = sortedEntries },
            Visuals = visuals,
        });

        Console.WriteLine($"[hvsc-extract] Saved {sortedEntries.Count} custom instruments ({visuals.Count} visuals) -> {outPath}");
        return 0;
    }

    public static int RunMedievalExport(string[] args)
    {
        string outPath = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
            ? args[0]
            : @"sidfonts\Medieval_Classics_8580_1x.sidfont";
        const string model = "8580";
        const uint sampleRate = 48000;

        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), model, multispeed: 1);
        var entries = new List<SidFontEntry>(built.Instruments.Count);
        var visuals = new List<SidFontVisualRecord>(built.Instruments.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ins in built.Instruments)
        {
            var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(ins, built.Tables, multispeed: 1);
            string cat = InferCategoryFromGenome(g, f);
            int probePitch = cat == "Bass" ? 45 : 60;
            var layer = SidFontLayer.FromNative(in g, in f, model);
            var tier = new SidFontTier
            {
                Kind = f.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = [model],
                NeedsFilter = f.FiltEnabled != 0,
                Loss = 0.25f,
                LoudnessDb = 0f,
                TableCost = layer.ComputeTableCost(),
                Layers = [layer],
            };
            float gateSec = cat == "Drums" ? 0.14f : 0.45f;
            var (wav, visRec) = SidFontRenderer.RenderTierMonoAndVisual(tier, probePitch, gateSec, 0.85f, 1, sampleRate, aaDecimation: true);
            double sumSq = 0.0;
            for (int i = 0; i < wav.Length; i++) sumSq += wav[i] * wav[i];
            float rms = wav.Length > 0 ? (float)Math.Sqrt(sumSq / wav.Length) : 0.01f;
            float gainDb = (float)(20.0 * Math.Log10(Math.Max(rms, 1e-6)));

            int visId = visuals.Count;
            visuals.Add(visRec);
            tier = tier with { LoudnessDb = gainDb };
            string insName = string.IsNullOrWhiteSpace(ins.Name) ? $"Inst{ins.Id:D2}" : ins.Name.Trim();
            string entryId = MakeUniqueId($"medieval:{ins.Id:D2}_{Slug(insName)}", seenIds);
            entries.Add(new SidFontEntry
            {
                Id = entryId,
                Name = insName,
                Category = cat,
                Tags = ["medieval", "preset"],
                PreviewPattern = cat == "Bass" ? "bass_octave" : "lead_phrase",
                Cells =
                [
                    new SidFontCell
                    {
                        Register = cat == "Bass" ? "low" : "mid",
                        Duration = "any",
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        LoudnessDb = gainDb,
                        VisualId = visId,
                        Effort = "preset",
                        Tiers = [tier],
                    }
                ],
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            });
        }

        string? parentDir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        SidFontArchive.Save(outPath, new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = SidFontArchive.FormatVersion,
                Id = "medieval_classics_8580_1x",
                Name = "Medieval Classics Preset Collection (MOS 8580, 1x)",
                Author = "ChipForge Studio",
                Description = "The 38 classic medieval SID instruments preserved as an optional .sidfont preset pack.",
                License = "MIT",
                PrimaryChip = model,
                Multispeed = 1,
                SupportedChipProfiles = [[model]],
                CreatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Coverage = SidFontArchive.ComputeCoverage(entries),
            },
            Bank = new SidFontBank { Entries = entries },
            Visuals = visuals,
        });

        Console.WriteLine($"[medieval-export] Saved {entries.Count} preset instruments -> {outPath}");
        return 0;
    }

    private static void ImportGt2Directory(
        string gt2Dir,
        string model,
        bool is6581,
        uint sampleRate,
        int maxInstruments,
        List<SidFontEntry> entries,
        List<SidFontVisualRecord> visuals,
        HashSet<string> seenSignatures,
        HashSet<string> seenIds,
        HashSet<string> seenDisplayNames)
    {
        int gt2Added = 0;

        foreach (string insPath in Directory.GetFiles(gt2Dir, "*.ins", SearchOption.AllDirectories))
        {
            if (entries.Count >= maxInstruments) break;
            try
            {
                string rawName = Path.GetFileNameWithoutExtension(insPath);
                var entry = SidFontInsCodec.ImportFromInsBytes(
                    File.ReadAllBytes(insPath),
                    out _,
                    out _,
                    entryId: MakeUniqueId($"gt2:{Slug(rawName)}", seenIds),
                    chip: model,
                    category: "Synth Lead",
                    fallbackName: $"GT2: {rawName}");
                if (entry.Cells.Count > 0 && entry.Cells[0].Tiers.Count > 0 && entry.Cells[0].Tiers[0].Layers.Count > 0)
                {
                    var tier = entry.Cells[0].Tiers[0];
                    var layer = tier.Layers[0];
                    var g = layer.ResolveGenome();
                    var f = layer.ResolveFilter();
                    string cat = InferCategoryFromGenome(g, f);
                    if (TryRenderTierAndValidate(tier, cat, 60, sampleRate, out var visRec, out float gainDb))
                    {
                        int visId = visuals.Count;
                        visuals.Add(visRec);
                        var updatedCell = entry.Cells[0] with { VisualId = visId, LoudnessDb = gainDb };
                        string uniqueName = MakeUniqueDisplayName($"GT2: {entry.Name}", seenDisplayNames);
                        entries.Add(entry with { Name = uniqueName, Category = cat, Tags = ["gt2", "ins"], Cells = [updatedCell] });
                        gt2Added++;
                    }
                }
            }
            catch { /* skip malformed */ }
        }

        foreach (string sngPath in Directory.GetFiles(gt2Dir, "*.sng", SearchOption.AllDirectories))
        {
            if (entries.Count >= maxInstruments) break;
            try
            {
                var song = SngReader.ReadBytes(File.ReadAllBytes(sngPath));
                string songBase = CleanName(Path.GetFileNameWithoutExtension(sngPath));
                foreach (var ins in song.Instruments)
                {
                    if (entries.Count >= maxInstruments) break;
                    if (ins.WtPtr == 0 && ins.Ad == 0 && ins.Sr == 0)
                        continue;

                    var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(ins, song.Tables, multispeed: 1);
                    string cat = InferCategoryFromGenome(g, f);
                    string sig;
                    unsafe { sig = $"gt2|{g.Ad:X2}|{g.Sr:X2}|{g.WtLen}|{g.WtWave[0]:X2},{g.WtWave[1]:X2},{g.WtWave[2]:X2}|{f.FiltEnabled}|{f.FiltMode}"; }
                    if (!seenSignatures.Add(sig))
                        continue;

                    int probePitch = cat == "Bass" ? 45 : 60;
                    var layer = SidFontLayer.FromNative(in g, in f, model);
                    var tier = new SidFontTier
                    {
                        Kind = f.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = [model],
                        NeedsFilter = f.FiltEnabled != 0,
                        Loss = 0.25f,
                        LoudnessDb = 0f,
                        TableCost = layer.ComputeTableCost(),
                        Layers = [layer],
                    };
                    if (!TryRenderTierAndValidate(tier, cat, probePitch, sampleRate, out var visRec, out float gainDb))
                        continue;

                    int visId = visuals.Count;
                    visuals.Add(visRec);
                    tier = tier with { LoudnessDb = gainDb };
                    string insName = CleanName(!string.IsNullOrWhiteSpace(ins.Name) ? ins.Name : $"Inst{ins.Id:D2}");
                    string entryId = MakeUniqueId($"gt2:{Slug(songBase)}_{Slug(insName)}", seenIds);
                    string uniqueName = MakeUniqueDisplayName($"GT2 {songBase}: {insName}", seenDisplayNames);
                    entries.Add(new SidFontEntry
                    {
                        Id = entryId,
                        Name = uniqueName,
                        Category = cat,
                        Tags = ["gt2", "sng", Slug(songBase)],
                        PreviewPattern = cat == "Bass" ? "bass_octave" : "lead_phrase",
                        Cells = [new SidFontCell { Register = cat == "Bass" ? "low" : "mid", Duration = "any", VelocityBand = "mid", Articulation = "retrigger", LoudnessDb = gainDb, VisualId = visId, Effort = "extracted", Tiers = [tier] }],
                        UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    });
                    gt2Added++;
                }
            }
            catch { /* skip non-GTS5 */ }
        }

        Console.WriteLine($"  GoatTracker2 (.sng/.ins) -> +{gt2Added,2} instruments");
    }

    private sealed record ExtractedCandidate(
        NativeSidGenome Genome,
        NativeFilterSpec Filter,
        string Category,
        string RoleTag,
        string RoleLabel,
        string Register,
        int ProbePitch,
        bool IsArp,
        int CreativityScore,
        string Signature);

    private static IEnumerable<ExtractedCandidate> ExtractVoiceCandidates(List<byte[]> frames, int voice, bool isNtsc)
    {
        int vOff = voice * 7;
        double clockHz = isNtsc ? 1022727.0 : 985248.0;
        bool prevGate = false;

        for (int f = 1; f < frames.Count - 4; f++)
        {
            byte ctrl0 = frames[f][vOff + 4];
            bool gate0 = (ctrl0 & 0x01) != 0;
            ushort freq0 = (ushort)(frames[f][vOff] | (frames[f][vOff + 1] << 8));
            bool risingGate = gate0 && !prevGate;
            prevGate = gate0;

            if (!risingGate || freq0 == 0 || (ctrl0 & 0xF0) == 0)
                continue;

            byte ad = frames[f][vOff + 5];
            byte sr = frames[f][vOff + 6];
            ushort pw0 = (ushort)(frames[f][vOff + 2] | ((frames[f][vOff + 3] & 0x0F) << 8));
            if (pw0 == 0 && (ctrl0 & 0x40) != 0)
                pw0 = 0x0800;

            double hz0 = freq0 * clockHz / 16777216.0;
            if (hz0 < 25.0 || hz0 > 4500.0)
                continue;
            double midi0 = 69.0 + 12.0 * Math.Log2(hz0 / 440.0);

            // Capture up to 10 frames of the note evolution
            var seq = new List<(byte Ctrl, int RelSt, ushort Pw)>(10);
            for (int k = 0; k < 10 && (f + k) < frames.Count; k++)
            {
                byte[] fr = frames[f + k];
                byte ck = fr[vOff + 4];
                if (k > 0 && (ck & 0x01) == 0)
                    break;
                ushort fk = (ushort)(fr[vOff] | (fr[vOff + 1] << 8));
                if (fk == 0) break;
                double hzk = fk * clockHz / 16777216.0;
                int relSt = (int)Math.Round(12.0 * Math.Log2(Math.Max(1.0, hzk) / hz0));
                ushort pwk = (ushort)(fr[vOff + 2] | ((fr[vOff + 3] & 0x0F) << 8));
                seq.Add((ck, relSt, pwk));
            }
            if (seq.Count == 0)
                continue;

            // Compress consecutive identical (Ctrl, RelSt) frames into GT2 delay rows
            var wtWave = new byte[16];
            var wtNote = new byte[16];
            int row = 0;
            int idx = 0;
            while (idx < seq.Count && row < 15)
            {
                byte c = seq[idx].Ctrl;
                int st = seq[idx].RelSt;
                int run = 1;
                while (idx + run < seq.Count && seq[idx + run].Ctrl == c && seq[idx + run].RelSt == st && run < 14)
                    run++;

                wtWave[row] = (byte)(c & 0xF7); // keep wave + gate, strip test/sync unless needed
                if ((wtWave[row] & 0xF0) == 0) wtWave[row] = 0x41;
                wtNote[row] = st >= 0 && st <= 36 ? (byte)st : (byte)0x80;
                row++;

                if (run > 1 && row < 15)
                {
                    wtWave[row] = (byte)Math.Clamp(run - 1, 1, 14);
                    wtNote[row] = 0x80;
                    row++;
                }
                idx += run;
            }
            if (row == 0) continue;

            var g = new NativeSidGenome();
            g.Ad = ad;
            g.Sr = sr;
            g.FirstWave = 0xFF;
            g.GateTimer = 0x42;
            g.WtLen = (byte)row;
            g.WtLoop = -1;
            unsafe
            {
                for (int r = 0; r < row; r++)
                {
                    g.WtWave[r] = wtWave[r];
                    g.WtNote[r] = wtNote[r];
                }
            }
            g.PtInit = (ushort)Math.Clamp((int)pw0, 0x0080, 0x0F00);
            if (seq.Count >= 3 && seq[1].Pw != pw0)
            {
                int dp = (int)seq[1].Pw - (int)pw0;
                g.PtAttTicks = 6;
                g.PtAttDelta = (sbyte)Math.Clamp(dp / 16, -32, 32);
            }

            bool hasVib = false;
            if (seq.Count >= 4 && seq.All(s => Math.Abs(s.RelSt) <= 1))
            {
                int minF = frames[f][vOff] | (frames[f][vOff + 1] << 8);
                int maxF = minF;
                for (int k = 1; k < Math.Min(6, seq.Count); k++)
                {
                    int fk = frames[f + k][vOff] | (frames[f + k][vOff + 1] << 8);
                    if (fk < minF) minF = fk;
                    if (fk > maxF) maxF = fk;
                }
                if (maxF - minF >= 8 && maxF - minF <= Math.Max(40, freq0 / 6))
                {
                    hasVib = true;
                    g.HasVib = 1;
                    g.VibDelay = 4;
                    g.VibCmp = 3;
                    g.VibShift = 3;
                }
            }

            var filt = new NativeFilterSpec();
            byte resFilt = frames[f][0x17];
            byte modeVol = frames[f][0x18];
            bool hasFilterSweep = false;
            if ((resFilt & (1 << voice)) != 0 && (modeVol & 0x70) != 0)
            {
                filt.FiltEnabled = 1;
                filt.FiltMode = (byte)(modeVol & 0x70);
                filt.FiltCutoff = frames[f][0x16];
                filt.FiltRes = (byte)((resFilt >> 4) & 0x0F);
                filt.FiltVoiceMask = 1;

                int cEnd = frames[Math.Min(frames.Count - 1, f + 5)][0x16];
                int dc = cEnd - filt.FiltCutoff;
                if (Math.Abs(dc) >= 8)
                {
                    hasFilterSweep = true;
                    filt.FiltEnvTicks = 6;
                    filt.FiltEnvStep = (sbyte)Math.Clamp(dc / 6, -32, 32);
                }
            }

            bool isNoiseHeavy = (ctrl0 & 0x80) != 0 && seq.Take(3).All(s => (s.Ctrl & 0x80) != 0);
            int distinctPositiveSt = seq.Select(s => s.RelSt).Where(st => st > 0 && st <= 24).Distinct().Count();
            bool isArp = distinctPositiveSt >= 2;
            int attNibble = (ad >> 4) & 0x0F;
            int decNibble = ad & 0x0F;
            int susNibble = (sr >> 4) & 0x0F;
            int relNibble = sr & 0x0F;

            int waveMask = 0;
            bool hasSync = false;
            bool hasRing = false;
            int activeWaveRows = 0;
            for (int r = 0; r < row; r++)
            {
                byte w = wtWave[r];
                if (w >= 0x10 && w < 0xF0)
                {
                    waveMask |= (w >> 4) & 0x0F;
                    if ((w & 0x02) != 0) hasSync = true;
                    if ((w & 0x04) != 0) hasRing = true;
                    activeWaveRows++;
                }
            }
            bool multiWave = System.Numerics.BitOperations.PopCount((uint)waveMask) >= 2;
            bool hasPwmSweep = g.PtAttDelta != 0;
            int pitchDrop = seq.Count >= 2 ? seq[0].RelSt - seq.Min(s => s.RelSt) : 0;

            string cat;
            string roleTag;
            string baseRole;
            string reg;
            int probePitch;

            if (isNoiseHeavy || (seq.Count <= 4 && pitchDrop >= 6))
            {
                cat = "Drums";
                roleTag = (ctrl0 & 0x80) != 0 ? "perc" : "kick";
                baseRole = (ctrl0 & 0x80) != 0 ? "Perc/Snare" : "Kick/Tom";
                reg = "mid";
                probePitch = 60;
            }
            else if (seq.Count <= 5 && pitchDrop >= 2 && !isArp)
            {
                cat = "Percussive";
                roleTag = "tom";
                baseRole = "Tom/Hit";
                reg = "mid";
                probePitch = 60;
            }
            else if ((hasSync || hasRing || (hasFilterSweep && pitchDrop >= 4)) && !isArp && midi0 > 48.0)
            {
                cat = "Synth Effects";
                roleTag = hasSync ? "sync" : (hasRing ? "ring" : "fx");
                baseRole = hasSync ? "Sync FX" : (hasRing ? "Ring FX" : "Sweep FX");
                reg = "mid";
                probePitch = 60;
            }
            else if (midi0 <= 52.0 && !isArp)
            {
                cat = "Bass";
                roleTag = "bass";
                baseRole = "Bass";
                reg = "low";
                probePitch = 45;
            }
            else if (attNibble == 0 && decNibble <= 5 && susNibble <= 5 && relNibble <= 5 && !isArp && midi0 > 52.0)
            {
                cat = "Chromatic Perc";
                roleTag = "pluck";
                baseRole = "Pluck/Bell";
                reg = midi0 >= 72.0 ? "high" : "mid";
                probePitch = midi0 >= 72.0 ? 72 : 60;
            }
            else if (attNibble >= 5)
            {
                cat = "Synth Pad";
                roleTag = "pad";
                baseRole = "Pad";
                reg = "mid";
                probePitch = 60;
            }
            else if (!isArp && susNibble >= 10 && !hasPwmSweep && !hasFilterSweep && multiWave)
            {
                cat = "Organ";
                roleTag = "organ";
                baseRole = "Organ";
                reg = "mid";
                probePitch = 60;
            }
            else if (isArp)
            {
                cat = "Synth Lead";
                roleTag = "arp";
                baseRole = "Arp";
                reg = "mid";
                probePitch = 60;
            }
            else
            {
                cat = "Synth Lead";
                roleTag = "lead";
                baseRole = "Lead";
                reg = midi0 >= 72.0 ? "high" : "mid";
                probePitch = midi0 >= 72.0 ? 72 : 60;
            }

            var traits = new List<string>(4);
            if (hasPwmSweep) traits.Add("PWM");
            if (hasFilterSweep) traits.Add("Sweep");
            else if (filt.FiltEnabled != 0) traits.Add("Flt");
            if (hasSync) traits.Add("Sync");
            if (hasRing) traits.Add("Ring");
            if (hasVib) traits.Add("Vib");
            if (multiWave) traits.Add("Morph");

            string roleLabel = traits.Count > 0
                ? $"{baseRole} · {string.Join("+", traits.Take(2))}"
                : baseRole;

            int score = 0;
            if (hasFilterSweep) score += 4;
            else if (filt.FiltEnabled != 0) score += 2;
            if (hasPwmSweep) score += 4;
            if (hasSync) score += 4;
            if (hasRing) score += 4;
            if (isArp) score += 3;
            if (multiWave) score += 3;
            if (hasVib) score += 2;
            if (activeWaveRows >= 3) score += 2;
            if (row <= 2 && !hasPwmSweep && filt.FiltEnabled == 0 && !hasVib && !hasSync && !hasRing)
                score -= 5;

            string sig = $"{cat}|{ad >> 5}|{sr >> 6}|{waveMask:X}|{(hasSync ? 1 : 0)}{(hasRing ? 1 : 0)}{(hasPwmSweep ? 1 : 0)}{(hasVib ? 1 : 0)}|{filt.FiltEnabled}|{filt.FiltMode >> 4}|{filt.FiltCutoff >> 5}|{(isArp ? 1 : 0)}";

            yield return new ExtractedCandidate(g, filt, cat, roleTag, roleLabel, reg, probePitch, isArp, score, sig);
        }
    }

    private static bool TryRenderTierAndValidate(
        SidFontTier tier,
        string category,
        int pitch,
        uint sampleRate,
        out SidFontVisualRecord visRec,
        out float gainDb)
    {
        float gateSec = category == "Drums" ? 0.14f : 0.45f;
        var (wav, vis) = SidFontRenderer.RenderTierMonoAndVisual(tier, pitch, gateSec, 0.85f, 1, sampleRate, aaDecimation: true);
        visRec = vis;
        gainDb = 0f;
        if (wav.Length == 0)
            return false;

        double sumSq = 0.0;
        for (int i = 0; i < wav.Length; i++)
            sumSq += wav[i] * wav[i];
        double rms = Math.Sqrt(sumSq / wav.Length);
        if (rms < 0.005)
            return false;

        gainDb = (float)(20.0 * Math.Log10(Math.Max(rms, 1e-6)));
        return true;
    }

    private static string InferCategoryFromGenome(NativeSidGenome g, NativeFilterSpec f)
    {
        int len = Math.Clamp((int)g.WtLen, 0, 16);
        bool hasNoise = false;
        unsafe
        {
            for (int i = 0; i < len; i++)
            {
                if ((g.WtWave[i] & 0xF0) == 0x80)
                    hasNoise = true;
            }
        }
        int att = (g.Ad >> 4) & 0x0F;
        if (hasNoise && (g.Sr >> 4) <= 2) return "Drums";
        if (att >= 5) return "Synth Pad";
        if (f.FiltEnabled != 0 && (f.FiltMode & 0x10) != 0 && (g.Sr >> 4) <= 6) return "Bass";
        return "Synth Lead";
    }

    private static string CleanName(string raw)
        => Regex.Replace(raw.Replace('_', ' ').Trim(), @"\s+", " ");

    private static string Slug(string s)
    {
        string lower = Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        return string.IsNullOrEmpty(lower) ? "inst" : lower;
    }

    private static string MakeUniqueId(string baseId, HashSet<string> seen)
    {
        if (seen.Add(baseId))
            return baseId;
        int i = 2;
        while (!seen.Add($"{baseId}_{i}"))
            i++;
        return $"{baseId}_{i}";
    }

    private static string MakeUniqueDisplayName(string baseName, HashSet<string> seen)
    {
        if (seen.Add(baseName))
            return baseName;
        int i = 2;
        while (!seen.Add($"{baseName} #{i}"))
            i++;
        return $"{baseName} #{i}";
    }
}
