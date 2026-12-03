using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Midi2Sid.Core;
using Midi2Sid.Core.SidFont;
using Midi2Sid.Gui.Services;

namespace Midi2Sid.Gui.ViewModels;

public sealed record SidFontPackItem(string Path, string Name, string Version, string Chip, int Multispeed, int EntryCount, string Summary);

public sealed record SidFontCategoryGroup(string Category, int Count, IReadOnlyList<SidFontEntryItem> Entries);

public sealed record SidFontEntryItem(
    string Id,
    string Name,
    string Category,
    string PackName,
    string BadgeText,
    bool UserLocked,
    int CellCount,
    SidFontEntry Entry,
    SidFontFile Pack);

/// <summary>One card in the 8-tier Variant Matrix (either stored directly or pruned/inherited with fallback info).</summary>
public sealed record SidFontTierCardItem(
    string Kind,
    string DisplayName,
    string SpecSummary,
    bool IsStored,
    bool IsSelected,
    string FallbackLabel,
    string LossText,
    string DeltaLossText,
    string CostText,
    string LayerSummary,
    IBrush AccentBrush,
    IBrush BorderBrush,
    SidFontTier? EffectiveTier);

public sealed record SidFontLayerInspectorItem(
    int Index,
    string Title,
    string AdsrText,
    string PulseText,
    string FilterText,
    string DetuneVolText,
    string WavetableText,
    SidFontLayer Layer);

/// <summary>ViewModel for the interactive .sidfont Visualizer &amp; Tester workspace.</summary>
public sealed partial class SidFontViewModel : ObservableObject, IDisposable
{
    private static readonly IBrush LossGreen = new SolidColorBrush(Color.Parse("#3DD6C6"));
    private static readonly IBrush LossAmber = new SolidColorBrush(Color.Parse("#F0B45A"));
    private static readonly IBrush LossRed = new SolidColorBrush(Color.Parse("#FF6B6B"));
    private static readonly IBrush MutedBorder = new SolidColorBrush(Color.Parse("#2B364A"));
    private static readonly IBrush SelectedBorder = new SolidColorBrush(Color.Parse("#FF9F2E"));
    private static readonly IBrush PrunedBrush = new SolidColorBrush(Color.Parse("#6F7C94"));

    private static readonly (string Kind, string Name, int Voices, int Chips, bool Filter, int MaxWt, string Spec)[] AllTierSpecs =
    [
        (SidFontTierKinds.Minimal,    "Minimal",      1, 1, false, 4,   "1V · 1-SID · ≤4 WT"),
        (SidFontTierKinds.Compact,    "Compact",      1, 1, true,  6,   "1V · 1-SID · ≤6 WT"),
        (SidFontTierKinds.Dry1v,      "Dry 1V",       1, 1, false, 16,  "1V · 1-SID · Dry"),
        (SidFontTierKinds.Filtered1v, "Filtered 1V",  1, 1, true,  16,  "1V · 1-SID · Filter"),
        (SidFontTierKinds.SameChip2v, "Same-Chip 2V", 2, 1, true,  16,  "2V · 1-SID"),
        (SidFontTierKinds.SameChip3v, "Same-Chip 3V", 3, 1, true,  16,  "3V · 1-SID"),
        (SidFontTierKinds.CrossSid2v, "Cross-SID 2V", 2, 2, true,  16,  "2V · 2-SID Stereo"),
        (SidFontTierKinds.CrossSid3v, "Cross-SID 3V", 3, 3, true,  16,  "3V · 3-SID Stereo"),
    ];

    private readonly SidFontAuditionService _audition = new();
    private SidFontStack _stack = new();
    private readonly List<string> _loadedPaths = [];

    public ObservableCollection<SidFontPackItem> LoadedPacks { get; } = [];
    public ObservableCollection<SidFontCategoryGroup> CategoryGroups { get; } = [];
    public ObservableCollection<SidFontTierCardItem> TierCards { get; } = [];
    public ObservableCollection<SidFontLayerInspectorItem> LayerDetails { get; } = [];

    public string[] RegisterOptions { get; } = ["low", "mid", "high"];
    public string[] DurationOptions { get; } = ["short", "long"];
    public string[] VelocityOptions { get; } = ["soft", "mid", "hard"];
    public string[] ArticulationOptions { get; } = ["retrigger", "legato"];

    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _hasPacks;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private SidFontEntryItem? _selectedEntry;
    [ObservableProperty] private int _selectedRegisterIndex = 1; // mid
    [ObservableProperty] private int _selectedDurationIndex = 1; // long
    [ObservableProperty] private int _selectedVelocityIndex = 1; // mid
    [ObservableProperty] private int _selectedArticulationIndex; // retrigger
    [ObservableProperty] private string _selectedTierKind = SidFontTierKinds.Filtered1v;
    [ObservableProperty] private SidFontTier? _activeTier;
    [ObservableProperty] private SidFontCell? _activeCell;
    [ObservableProperty] private string _activeCellSummary = "";
    [ObservableProperty] private string _lossBreakdownText = "";
    [ObservableProperty] private bool _isRenderingVisuals;
    [ObservableProperty] private SidFontVisualRecord? _referenceVisual;
    [ObservableProperty] private SidFontVisualRecord? _liveSidVisual;

    public event Action? VisualsUpdated;

    public SidFontViewModel()
    {
        TryAutoLoadKnownSidFonts();
    }

    public bool HasActiveEntry => SelectedEntry is not null;
    public bool HasActiveTier => ActiveTier is not null;

    partial void OnSearchQueryChanged(string value) => RebuildCategoryBrowser();

    partial void OnSelectedEntryChanged(SidFontEntryItem? value)
    {
        OnPropertyChanged(nameof(HasActiveEntry));
        RefreshActiveCellAndTiers();
    }

    partial void OnSelectedRegisterIndexChanged(int value) => RefreshActiveCellAndTiers();
    partial void OnSelectedDurationIndexChanged(int value) => RefreshActiveCellAndTiers();
    partial void OnSelectedVelocityIndexChanged(int value) => RefreshActiveCellAndTiers();
    partial void OnSelectedArticulationIndexChanged(int value) => RefreshActiveCellAndTiers();

    public void LoadPackFile(string path, bool append = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var pack = SidFontArchive.Load(path);
            if (!append)
            {
                _loadedPaths.Clear();
                LoadedPacks.Clear();
                _stack = new SidFontStack();
            }

            _loadedPaths.Add(path);
            _stack.AddPack(pack);
            LoadedPacks.Add(new SidFontPackItem(
                path,
                string.IsNullOrWhiteSpace(pack.Manifest.Name) ? Path.GetFileNameWithoutExtension(path) : pack.Manifest.Name,
                pack.Manifest.Version,
                pack.Manifest.PrimaryChip,
                pack.Manifest.Multispeed,
                pack.Bank.Entries.Count,
                $"{pack.Manifest.PrimaryChip} · {pack.Manifest.Multispeed}× · {pack.Bank.Entries.Count} Inst."));

            HasPacks = LoadedPacks.Count > 0;
            StatusMessage = $"{Path.GetFileName(path)} geladen ({pack.Bank.Entries.Count} Instrumente, {pack.Visuals.Count} Visuals).";
            RebuildCategoryBrowser();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Fehler beim Laden: {ex.Message}";
        }
    }

    public void ClearPacks()
    {
        _audition.Stop();
        _loadedPaths.Clear();
        LoadedPacks.Clear();
        CategoryGroups.Clear();
        TierCards.Clear();
        LayerDetails.Clear();
        _stack = new SidFontStack();
        HasPacks = false;
        SelectedEntry = null;
        ActiveCell = null;
        ActiveTier = null;
        ReferenceVisual = null;
        LiveSidVisual = null;
        StatusMessage = "";
        VisualsUpdated?.Invoke();
    }

    public void SelectEntry(SidFontEntryItem? item)
    {
        if (item is null) return;
        SelectedEntry = item;
    }

    public void SelectTierCard(string kind)
    {
        SelectedTierKind = kind;
        RefreshTierSelectionAndDetails();
    }

    public void AuditionSingleNote()
    {
        if (ActiveTier is not { } tier) return;
        int pitch = ResolveAuditPitch();
        float gate = SelectedDurationIndex == 0 ? 0.28f : 0.95f;
        float vel = SelectedVelocityIndex switch { 0 => 0.45f, 2 => 1.0f, _ => 0.78f };
        int ms = SelectedEntry?.Pack.Manifest.Multispeed ?? 1;
        var pcm = SidFontAuditionService.RenderStereoNote(tier, pitch, gate, vel, ms);
        _audition.PlayStereoPcm(pcm);
    }

    public void AuditionChordOrPattern()
    {
        if (ActiveTier is not { } tier) return;
        int root = ResolveAuditPitch();
        float vel = SelectedVelocityIndex switch { 0 => 0.48f, 2 => 0.98f, _ => 0.78f };
        int ms = SelectedEntry?.Pack.Manifest.Multispeed ?? 1;
        bool isPerc = SelectedEntry?.Entry.GmPercNote is not null;

        List<(int Pitch, float StartSec, float GateSec, float Vel)> notes = isPerc
            ? [(root, 0.00f, 0.18f, vel), (root, 0.25f, 0.18f, vel * 0.8f), (root, 0.50f, 0.18f, vel), (root, 0.75f, 0.22f, vel * 0.9f)]
            : [(root, 0.00f, 0.35f, vel), (root + 4, 0.22f, 0.35f, vel * 0.9f), (root + 7, 0.44f, 0.40f, vel * 0.95f),
               (root, 0.86f, 0.85f, vel * 0.85f), (root + 4, 0.86f, 0.85f, vel * 0.8f), (root + 7, 0.86f, 0.85f, vel * 0.85f)];

        var pcm = SidFontAuditionService.RenderStereoSequence(tier, notes, ms);
        _audition.PlayStereoPcm(pcm);
    }

    public void QuickSwitchAndAudition(string tierKind)
    {
        SelectTierCard(tierKind);
        AuditionSingleNote();
    }

    public void StopAudition() => _audition.Stop();

    public void ExportLayerToIns(string path, int layerIndex = 0)
    {
        if (ActiveTier is not { } tier || tier.Layers.Count == 0) return;
        int idx = Math.Clamp(layerIndex, 0, tier.Layers.Count - 1);
        string name = SelectedEntry?.Name ?? "SidFont Inst";
        int ms = SelectedEntry?.Pack.Manifest.Multispeed ?? 1;
        SidFontInsCodec.ExportToInsFile(path, tier.Layers[idx], name, ms);
        StatusMessage = $".ins exportiert: {Path.GetFileName(path)} (Layer {idx + 1})";
    }

    public void ImportInsIntoUserOverlay(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        var entry = SidFontInsCodec.ImportFromInsFile(path);
        var manifest = new SidFontManifest
        {
            Id = "user-ins-overlay",
            Name = "User (.ins Import)",
            Author = "User",
            Version = "1.0.0",
            PrimaryChip = "8580",
            Multispeed = 1,
        };
        var pack = new SidFontFile
        {
            Manifest = manifest,
            Bank = new SidFontBank { Entries = [entry] },
            Visuals = [],
        };
        _stack.AddPack(pack);
        LoadedPacks.Add(new SidFontPackItem(path, manifest.Name, manifest.Version, manifest.PrimaryChip, manifest.Multispeed, 1, $"8580 · 1× · 1 Inst. (User)"));
        HasPacks = true;
        RebuildCategoryBrowser();
        StatusMessage = $".ins importiert als user_locked: {entry.Name}";

        foreach (var grp in CategoryGroups)
        {
            var match = grp.Entries.FirstOrDefault(e => e.Id == entry.Id);
            if (match is not null)
            {
                SelectedEntry = match;
                break;
            }
        }
    }

    private void RebuildCategoryBrowser()
    {
        string prevId = SelectedEntry?.Id ?? "";
        CategoryGroups.Clear();
        var byCat = _stack.GetEntriesByCategory();
        string q = (SearchQuery ?? "").Trim();

        var orderedCats = new List<string>();
        foreach (var c in SidFontCategories.AllCategories)
            if (byCat.ContainsKey(c)) orderedCats.Add(c);
        foreach (var c in byCat.Keys)
            if (!orderedCats.Contains(c, StringComparer.OrdinalIgnoreCase)) orderedCats.Add(c);

        SidFontEntryItem? toSelect = null;
        foreach (var cat in orderedCats)
        {
            if (!byCat.TryGetValue(cat, out var entries)) continue;
            var items = new List<SidFontEntryItem>();
            foreach (var e in entries)
            {
                if (q.Length > 0 &&
                    !e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !e.Id.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !cat.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !(e.Tags?.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)) ?? false))
                    continue;

                var resolved = _stack.ResolveById(e.Id);
                if (resolved is null) continue;
                string badge = e.GmProgram is { } gp ? $"GM {gp:D3}"
                    : e.GmPercNote is { } pn ? $"DR {pn:D2}"
                    : "C64";
                var item = new SidFontEntryItem(e.Id, e.Name, cat, resolved.Value.Pack.Manifest.Name, badge, e.UserLocked, e.Cells.Count, e, resolved.Value.Pack);
                items.Add(item);
                if (e.Id == prevId) toSelect = item;
            }
            if (items.Count > 0)
                CategoryGroups.Add(new SidFontCategoryGroup(cat, items.Count, items));
        }

        if (toSelect is not null)
            SelectedEntry = toSelect;
        else if (CategoryGroups.Count > 0 && CategoryGroups[0].Entries.Count > 0)
            SelectedEntry = CategoryGroups[0].Entries[0];
        else
            SelectedEntry = null;
    }

    private void RefreshActiveCellAndTiers()
    {
        if (SelectedEntry is not { } item)
        {
            ActiveCell = null;
            ActiveTier = null;
            TierCards.Clear();
            LayerDetails.Clear();
            ActiveCellSummary = "";
            LossBreakdownText = "";
            ReferenceVisual = null;
            LiveSidVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }

        string reg = RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        string dur = DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        string vel = VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        string art = ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];

        var cell = FindBestMatchingCell(item.Entry.Cells, reg, dur, vel, art);
        ActiveCell = cell;
        if (cell is null)
        {
            ActiveCellSummary = "Keine Zelle vorhanden.";
            TierCards.Clear();
            LayerDetails.Clear();
            ActiveTier = null;
            ReferenceVisual = null;
            LiveSidVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }

        ActiveCellSummary = $"{item.Name}  ·  {cell.Register}/{cell.Duration}/{cell.VelocityBand}/{cell.Articulation}  ·  {cell.LoudnessDb:+0.0;-0.0;0.0} dB  ·  {cell.Tiers.Count} gespeicherte Tiers";

        // Load SF2 Reference Visual from visuals.bin if present
        ReferenceVisual = cell.VisualId is { } vid && vid >= 0 && vid < item.Pack.Visuals.Count
            ? item.Pack.Visuals[vid]
            : null;

        RefreshTierSelectionAndDetails();
    }

    private void RefreshTierSelectionAndDetails()
    {
        TierCards.Clear();
        LayerDetails.Clear();

        if (ActiveCell is not { } cell || SelectedEntry is not { } entryItem)
        {
            ActiveTier = null;
            OnPropertyChanged(nameof(HasActiveTier));
            return;
        }

        string primaryChip = string.IsNullOrWhiteSpace(entryItem.Pack.Manifest.PrimaryChip) ? "8580" : entryItem.Pack.Manifest.PrimaryChip;
        var storedByKind = cell.Tiers.ToDictionary(t => t.Kind, StringComparer.OrdinalIgnoreCase);

        // Compute baseline (cheapest stored tier) for Δloss display
        float baselineLoss = cell.Tiers.Count > 0
            ? cell.Tiers.OrderBy(t => SidFontTierKinds.GetOrderRank(t.Kind)).First().Loss
            : 0f;

        SidFontTier? chosenEffective = null;

        foreach (var spec in AllTierSpecs)
        {
            bool isStored = storedByKind.TryGetValue(spec.Kind, out var storedTier);
            bool isSelected = string.Equals(SelectedTierKind, spec.Kind, StringComparison.OrdinalIgnoreCase);

            string[] availChips = Enumerable.Repeat(primaryChip, spec.Chips).ToArray();
            SidFontTierSelection? sel = SidFontStack.SelectBestTier(cell, spec.Voices, availChips, spec.Filter, spec.MaxWt);
            SidFontTier? effective = isStored ? storedTier : sel?.Tier;

            if (isSelected)
                chosenEffective = effective;

            string fallbackLbl = isStored
                ? ""
                : (effective is not null ? $"→ nutzt {effective.Kind} (geprunt)" : "nicht verfügbar");

            float loss = effective?.Loss ?? 0f;
            float dLoss = effective is not null ? Math.Max(0f, baselineLoss - effective.Loss) : 0f;
            int wt = effective?.TableCost?.WtRows ?? (effective?.Layers.Sum(l => l.Genome?.WtRows.Count ?? 0) ?? 0);

            string lossTxt = effective is not null ? $"Loss {loss:F3}" : "—";
            string deltaTxt = isStored && dLoss > 0.0005f ? $"−{dLoss:F3}" : (isStored ? "Basis" : "");
            string costTxt = effective is not null ? $"WT {wt} · {effective.Voices}V/{Math.Max(1, effective.Chips.Count)}S" : "";
            string layerSum = effective is not null
                ? string.Join(" + ", effective.Layers.Select(l =>
                    $"{l.Chip}{(l.Filter is { Enabled: > 0 } ? " FLT" : "")}{(MathF.Abs(l.DetuneCents) > 0.5f ? $" {l.DetuneCents:+0;-0}c" : "")} V${l.LayerVol:X1}"))
                : "";

            IBrush accent = !isStored
                ? PrunedBrush
                : loss <= 0.16f ? LossGreen : loss <= 0.28f ? LossAmber : LossRed;
            IBrush border = isSelected ? SelectedBorder : MutedBorder;

            TierCards.Add(new SidFontTierCardItem(
                spec.Kind, spec.Name, spec.Spec, isStored, isSelected, fallbackLbl,
                lossTxt, deltaTxt, costTxt, layerSum, accent, border, effective));
        }

        ActiveTier = chosenEffective ?? cell.Tiers.FirstOrDefault();
        OnPropertyChanged(nameof(HasActiveTier));

        if (ActiveTier is { } t)
        {
            LossBreakdownText = t.LossBreakdown is { } lb
                ? $"ERB {lb.Erb:F3} · ENV {lb.Env:F3} · VIB {lb.Vib:F3} · CHR {lb.Chroma:F3} · CLK {lb.Click:F3}"
                : $"Gesamt-Loss: {t.Loss:F3}";

            for (int i = 0; i < t.Layers.Count; i++)
            {
                var l = t.Layers[i];
                var g = l.Genome;
                string adsr = g is not null ? $"AD ${g.Ad:X2} · SR ${g.Sr:X2} · FW ${g.FirstWave:X2} · GT ${g.GateTimer:X2}" : "—";
                string pulse = g is not null ? $"PW ${g.PtInit:X3} · Att {g.PtAttTicks}/{g.PtAttDelta} · LFO {g.PtLfoTicks}/{g.PtLfoSpeed}" : "—";
                string flt = l.Filter is { Enabled: > 0 } f
                    ? $"Mode {FormatFilterMode(f.Mode)} · Cut ${f.Cutoff:X2} · Res ${f.Res:X1} · Env {f.EnvStart}/{f.EnvTicks}"
                    : "Filter AUS (Dry)";
                string dv = $"Chip MOS {l.Chip} · Detune {l.DetuneCents:+0.0;-0.0;0.0}c · $D418 Vol ${l.LayerVol:X1}";
                string wtStr = g is not null && g.WtRows.Count > 0
                    ? string.Join("  ", g.WtRows.Select((r, idx) => $"{idx:D2}:{r.Wave:X2}/{r.Note:X2}"))
                    : "—";

                LayerDetails.Add(new SidFontLayerInspectorItem(i + 1, $"Layer {i + 1} · SID {i + 1}", adsr, pulse, flt, dv, wtStr, l));
            }

            _ = RenderLiveVisualAsync(t);
        }
        else
        {
            LossBreakdownText = "";
            LiveSidVisual = null;
            VisualsUpdated?.Invoke();
        }
    }

    private async Task RenderLiveVisualAsync(SidFontTier tier)
    {
        IsRenderingVisuals = true;
        int pitch = ResolveAuditPitch();
        float gate = SelectedDurationIndex == 0 ? 0.28f : 0.90f;
        float vel = SelectedVelocityIndex switch { 0 => 0.45f, 2 => 1.0f, _ => 0.78f };
        int ms = SelectedEntry?.Pack.Manifest.Multispeed ?? 1;

        var (_, vis) = await Task.Run(() => SidFontAuditionService.RenderMonoAndVisual(tier, pitch, gate, vel, ms));
        if (ReferenceEquals(ActiveTier, tier))
        {
            LiveSidVisual = vis;
            VisualsUpdated?.Invoke();
        }
        IsRenderingVisuals = false;
    }

    private int ResolveAuditPitch()
    {
        if (SelectedEntry?.Entry.GmPercNote is { } perc) return perc;
        return SelectedRegisterIndex switch { 0 => 48, 2 => 72, _ => 60 }; // C3 / C4 / C5
    }

    private static SidFontCell? FindBestMatchingCell(List<SidFontCell> cells, string reg, string dur, string vel, string art)
    {
        if (cells.Count == 0) return null;
        return cells
            .OrderByDescending(c => (c.Register == reg ? 8 : c.Register == "any" ? 4 : 0)
                                  + (c.Duration == dur ? 4 : c.Duration == "any" ? 2 : 0)
                                  + (c.VelocityBand == vel ? 2 : 0)
                                  + (c.Articulation == art ? 1 : 0))
            .First();
    }

    private static string FormatFilterMode(byte mode)
    {
        var parts = new List<string>(3);
        if ((mode & 1) != 0) parts.Add("LP");
        if ((mode & 2) != 0) parts.Add("BP");
        if ((mode & 4) != 0) parts.Add("HP");
        return parts.Count > 0 ? string.Join("+", parts) : $"${mode:X2}";
    }

    private void TryAutoLoadKnownSidFonts()
    {
        string[] candidates =
        [
            @"C:\Users\Andre\.gemini\antigravity\brain\93520723-7ccb-40c8-8092-d019e77f2752\scratch\sidfont_build\Default_GM_8580_1x.sidfont",
            Path.Combine(AppContext.BaseDirectory, "sidfonts", "Default_GM_8580_1x.sidfont"),
        ];
        foreach (var c in candidates)
        {
            if (File.Exists(c))
            {
                LoadPackFile(c, append: false);
                return;
            }
        }
    }

    public void Dispose() => _audition.Dispose();
}
