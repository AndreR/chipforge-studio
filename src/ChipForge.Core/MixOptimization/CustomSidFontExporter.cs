using System.Globalization;
using System.Text;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

/// <summary>
/// Exports song-local (combo or mix-tuned) <see cref="InstrumentDef"/> patches into a user-chosen
/// <c>.sidfont</c> v1 ZIP archive, creating a new archive or updating/appending to an existing one.
/// </summary>
public static class CustomSidFontExporter
{
    public static SidFontEntry ExportInstrumentToCustomSidFont(
        string targetSidFontPath,
        InstrumentDef inst,
        SongTables tables,
        string sidModel,
        int multispeed,
        IReadOnlyList<int>? comboProgs = null,
        string? entryId = null,
        string? entryName = null,
        IReadOnlyList<InstrumentDef>? allInstruments = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSidFontPath);
        ArgumentNullException.ThrowIfNull(inst);
        ArgumentNullException.ThrowIfNull(tables);

        int safeMs = Math.Max(1, multispeed);
        string chip = (!string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase))
            ? "6581"
            : "8580";

        var (genome, filter, _, _) = GenomeTables.ReadGenomeDetailed(inst, tables, safeMs);
        byte layerVol = Math.Clamp(inst.PrimaryLayerVol, (byte)1, (byte)15);
        var layer0 = SidFontLayer.FromNative(in genome, in filter, chip, detuneCents: 0f, layerVol: layerVol);

        var layers = new List<SidFontLayer> { layer0 };
        var extraSpecs = inst.ExtraLayers is { Count: > 0 } el
            ? el
            : (inst.DualLayerInstId >= 1 ? [new ExtraVoiceLayerSpec(inst.DualLayerInstId, CrossChip: false)] : []);

        bool anyCrossChip = false;
        if (allInstruments is not null && extraSpecs.Count > 0)
        {
            var instById = new Dictionary<int, InstrumentDef>(allInstruments.Count);
            foreach (var candidate in allInstruments)
            {
                instById.TryAdd(candidate.Id, candidate);
            }
            foreach (var spec in extraSpecs)
            {
                if (spec.InstId < 1 || !instById.TryGetValue(spec.InstId, out var subInst))
                    continue;
                var (sg, sf, _, _) = GenomeTables.ReadGenomeDetailed(subInst, tables, safeMs);
                byte subVol = Math.Clamp(spec.LayerVol > 0 ? spec.LayerVol : subInst.PrimaryLayerVol, (byte)1, (byte)15);
                layers.Add(SidFontLayer.FromNative(in sg, in sf, chip, detuneCents: spec.DetuneCents, layerVol: subVol));
                if (spec.CrossChip)
                    anyCrossChip = true;
            }
        }

        bool needsFilter = layers.Any(l => l.ResolveFilter().FiltEnabled != 0);
        int wtRows = 0, ptRows = 0, ftRows = 0;
        foreach (var l in layers)
        {
            var c = l.ComputeTableCost();
            wtRows += c.WtRows;
            ptRows += c.PtRows;
            ftRows += c.FtRows;
        }
        var tableCost = new SidFontTableCost { WtRows = wtRows, PtRows = ptRows, FtRows = ftRows };

        string tierKind;
        int voices;
        List<string> chips;

        if (layers.Count > 1)
        {
            voices = layers.Count;
            string defaultMultiKind = (layers.Count, anyCrossChip) switch
            {
                ( >= 3, true) => SidFontTierKinds.CrossSid3v,
                ( >= 3, false) => SidFontTierKinds.SameChip3v,
                (_, true) => SidFontTierKinds.CrossSid2v,
                _ => SidFontTierKinds.SameChip2v,
            };
            tierKind = inst.SidFontTierKind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v
                or SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
                ? inst.SidFontTierKind!
                : defaultMultiKind;
            chips = anyCrossChip ? layers.Select(l => l.Chip).ToList() : [chip];
        }
        else
        {
            bool isSingleRingMod2v = string.Equals(inst.SidFontTierKind, SidFontTierKinds.SameChip2v, StringComparison.OrdinalIgnoreCase)
                && layer0.HasModBits();
            voices = isSingleRingMod2v ? 2 : 1;
            tierKind = !string.IsNullOrWhiteSpace(inst.SidFontTierKind)
                ? inst.SidFontTierKind!
                : (needsFilter ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v);

            if (!isSingleRingMod2v
                && tierKind is not (SidFontTierKinds.Dry1v or SidFontTierKinds.Filtered1v or SidFontTierKinds.Minimal or SidFontTierKinds.Compact))
            {
                tierKind = needsFilter ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v;
            }
            chips = [chip];
        }

        var tier = new SidFontTier
        {
            Kind = tierKind,
            Voices = voices,
            Chips = chips,
            NeedsFilter = needsFilter,
            Loss = 0f,
            LoudnessDb = inst.LufsProfile is { } lp ? (float)(-16.0 - lp.AvgSustainLufs) : null,
            TableCost = tableCost,
            Layers = layers,
            Origin = SidFontTierOrigins.Native,
        };

        SidFontVisualRecord? visual = null;
        if (NativeDsp.IsAvailable())
        {
            var (_, vis) = SidFontRenderer.RenderTierMonoAndVisual(
                tier,
                midiPitch: 60,
                gateSec: 0.70f,
                velocityDyn: 0.85f,
                multispeed: safeMs);
            visual = vis;
        }

        string resolvedName = !string.IsNullOrWhiteSpace(entryName)
            ? entryName.Trim()
            : (!string.IsNullOrWhiteSpace(inst.Name) ? inst.Name.Trim() : "Custom SID Patch");

        int[] distinctComboProgs = comboProgs is { Count: >= 2 }
            ? [.. comboProgs.Where(p => p is >= 0 and <= 127).Distinct().OrderBy(p => p)]
            : [];
        bool isCombo = distinctComboProgs.Length >= 2 || inst.IsSongLocalCombo;

        string resolvedId;
        if (!string.IsNullOrWhiteSpace(entryId))
        {
            resolvedId = entryId.Trim();
        }
        else if (distinctComboProgs.Length >= 2)
        {
            resolvedId = $"combo:{SidFontEntry.BuildComboProgramKey(distinctComboProgs)}_{SanitizeId(resolvedName)}";
        }
        else if (!string.IsNullOrWhiteSpace(inst.SidFontEntryId)
            && !inst.SidFontEntryId.StartsWith("songlocal:", StringComparison.OrdinalIgnoreCase))
        {
            resolvedId = inst.SidFontEntryId.Trim();
        }
        else
        {
            resolvedId = $"user:{SanitizeId(resolvedName)}";
        }

        string reg = "mid";
        string dur = "any";
        string vel = "mid";
        string art = "retrigger";
        if (!string.IsNullOrWhiteSpace(inst.SidFontCellKey)
            && SidFontCellKey.TryParse(inst.SidFontCellKey, out string pr, out string pd, out string pv, out string pa))
        {
            reg = pr;
            dur = pd;
            vel = pv;
            art = pa;
        }

        IReadOnlyList<SidFontComboLayer>? comboLayers = distinctComboProgs.Length >= 2
            ? distinctComboProgs.Select(p => new SidFontComboLayer { Bank = 0, Program = p, Gain = 1.0f, Transpose = 0 }).ToList()
            : null;

        int? gmProg = (!isCombo && inst.BaseProg is >= 0 and <= 127) ? inst.BaseProg : null;
        string category = isCombo
            ? SidFontCategories.Combo
            : (gmProg is { } gp ? SidFontCategories.ForGmProgram(gp) : SidFontCategories.User);

        var tags = new List<string> { "Custom", "SongExport" };
        if (isCombo)
            tags.Add("Combo");

        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var newVisuals = new List<SidFontVisualRecord>(1);
        int? newVisualId = null;
        if (visual is not null)
        {
            newVisualId = 0;
            newVisuals.Add(visual);
        }

        var entry = new SidFontEntry
        {
            Id = resolvedId,
            Name = resolvedName,
            Category = category,
            Tags = tags,
            GmProgram = gmProg,
            ComboLayers = comboLayers,
            UserLocked = true,
            VelocityMode = "cutoff_and_sustain",
            UpdatedUtc = nowUtc,
            Cells =
            [
                new SidFontCell
                {
                    Register = reg,
                    Duration = dur,
                    VelocityBand = vel,
                    Articulation = art,
                    LoudnessDb = tier.LoudnessDb ?? 0f,
                    VisualId = newVisualId,
                    Tiers = [tier],
                }
            ],
        };

        string fullPath = Path.GetFullPath(targetSidFontPath);
        SidFontFile archiveFile;
        SidFontEntry finalEntry = entry;

        if (File.Exists(fullPath))
        {
            var existing = SidFontArchive.Load(fullPath);
            int existingMs = Math.Max(1, existing.Manifest.Multispeed);
            if (existingMs != safeMs)
            {
                throw new InvalidOperationException(
                    $"Cannot export {safeMs}x instrument '{resolvedName}' into '{Path.GetFileName(fullPath)}': archive multispeed is {existingMs}x.");
            }

            var workingVisuals = existing.Visuals.Select(v => v.Clone()).ToList();
            var newCell = entry.Cells[0];
            var mergedEntriesRaw = new List<SidFontEntry>(existing.Bank.Entries.Count + 1);
            bool updatedExisting = false;

            foreach (var prev in existing.Bank.Entries)
            {
                if (!string.Equals(prev.Id, resolvedId, StringComparison.Ordinal))
                {
                    mergedEntriesRaw.Add(prev);
                    continue;
                }

                updatedExisting = true;
                var updatedCells = new List<SidFontCell>(prev.Cells.Count + 1);
                bool matchedCell = false;

                foreach (var prevCell in prev.Cells)
                {
                    if (string.Equals(prevCell.Register, reg, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(prevCell.Duration, dur, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(prevCell.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(prevCell.Articulation, art, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedCell = true;
                        var mergedTiers = new List<SidFontTier>(prevCell.Tiers.Count + 1);
                        bool replacedTier = false;
                        foreach (var pt in prevCell.Tiers)
                        {
                            if (string.Equals(pt.Kind, tier.Kind, StringComparison.OrdinalIgnoreCase))
                            {
                                mergedTiers.Add(tier);
                                replacedTier = true;
                            }
                            else
                            {
                                mergedTiers.Add(pt);
                            }
                        }
                        if (!replacedTier)
                            mergedTiers.Add(tier);

                        mergedTiers.Sort((a, b) => SidFontTierKinds.GetOrderRank(a.Kind).CompareTo(SidFontTierKinds.GetOrderRank(b.Kind)));

                        int? cellVisId = prevCell.VisualId;
                        if (visual is not null)
                        {
                            if (cellVisId is { } vid && vid >= 0 && vid < workingVisuals.Count)
                            {
                                workingVisuals[vid] = visual;
                            }
                            else
                            {
                                cellVisId = workingVisuals.Count;
                                workingVisuals.Add(visual);
                            }
                        }

                        updatedCells.Add(prevCell with
                        {
                            LoudnessDb = tier.LoudnessDb ?? prevCell.LoudnessDb,
                            VisualId = cellVisId,
                            Tiers = mergedTiers,
                        });
                    }
                    else
                    {
                        updatedCells.Add(prevCell);
                    }
                }

                if (!matchedCell)
                {
                    int? appendedVisId = null;
                    if (visual is not null)
                    {
                        appendedVisId = workingVisuals.Count;
                        workingVisuals.Add(visual);
                    }
                    updatedCells.Add(newCell with { VisualId = appendedVisId });
                }

                var mergedTags = new List<string>(prev.Tags ?? []);
                foreach (string t in tags)
                {
                    if (!mergedTags.Contains(t, StringComparer.OrdinalIgnoreCase))
                        mergedTags.Add(t);
                }

                finalEntry = prev with
                {
                    Name = !string.IsNullOrWhiteSpace(entryName) ? resolvedName : prev.Name,
                    Category = string.IsNullOrWhiteSpace(prev.Category) ? category : prev.Category,
                    Tags = mergedTags,
                    GmProgram = prev.GmProgram ?? gmProg,
                    ComboLayers = comboLayers ?? prev.ComboLayers,
                    UserLocked = true,
                    UpdatedUtc = nowUtc,
                    Cells = updatedCells,
                };
                mergedEntriesRaw.Add(finalEntry);
            }

            if (!updatedExisting)
            {
                int? appendedVisId = null;
                if (visual is not null)
                {
                    appendedVisId = workingVisuals.Count;
                    workingVisuals.Add(visual);
                }
                finalEntry = entry with { Cells = [newCell with { VisualId = appendedVisId }] };
                mergedEntriesRaw.Add(finalEntry);
            }

            // Compact & remap visuals.bin cleanly across all entries.
            var compactedVisuals = new List<SidFontVisualRecord>();
            var compactedEntries = new List<SidFontEntry>(mergedEntriesRaw.Count);
            foreach (var me in mergedEntriesRaw)
            {
                var remapped = SidFontArchive.CloneEntryWithRemappedVisuals(me, workingVisuals, compactedVisuals);
                if (string.Equals(remapped.Id, finalEntry.Id, StringComparison.Ordinal))
                    finalEntry = remapped;
                compactedEntries.Add(remapped);
            }

            archiveFile = new SidFontFile
            {
                Manifest = existing.Manifest with
                {
                    UpdatedUtc = nowUtc,
                    Coverage = SidFontArchive.ComputeCoverage(compactedEntries),
                },
                Bank = new SidFontBank { Entries = compactedEntries },
                Visuals = compactedVisuals,
            };
        }
        else
        {
            string packName = Path.GetFileNameWithoutExtension(fullPath);
            if (string.IsNullOrWhiteSpace(packName))
                packName = "Custom SidFont";

            var manifest = new SidFontManifest
            {
                FormatVersion = 1,
                Id = $"user.{SanitizeId(packName)}",
                Name = packName,
                Author = "ChipForge Studio User",
                Version = "1.0.0",
                Description = "Song-exported custom & combo SID instruments.",
                CreatedUtc = nowUtc,
                UpdatedUtc = nowUtc,
                Multispeed = safeMs,
                PrimaryChip = chip,
                SupportedChipProfiles = [[chip]],
                Engine = new SidFontEngineInfo(),
                Coverage = SidFontArchive.ComputeCoverage([entry]),
            };

            archiveFile = new SidFontFile
            {
                Manifest = manifest,
                Bank = new SidFontBank { Entries = [entry] },
                Visuals = newVisuals,
            };
        }

        SidFontArchive.Save(fullPath, archiveFile);
        return finalEntry;
    }

    private static string SanitizeId(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
                sb.Append(c);
            else if (c is ' ' or '-' or '.')
                sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "custom_patch";
    }
}
