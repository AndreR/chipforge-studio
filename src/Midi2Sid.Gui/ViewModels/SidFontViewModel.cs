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
using Midi2Sid.Gui.State;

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

public sealed record SidFontQuadCell(
    int RegisterIndex,
    int VelocityIndex,
    int DurationIndex,
    int ArticulationIndex,
    bool IsExact,
    bool IsSelected,
    string MainText,
    string Tooltip,
    IBrush AccentBrush,
    IBrush BorderBrush,
    double ContentOpacity);

public sealed record SidFontMatrixCell(
    int RegisterIndex,
    int VelocityIndex,
    bool HasAnyExact,
    bool HasSelectedQuad,
    IReadOnlyList<SidFontQuadCell> Quads);

/// <summary>ViewModel for the interactive .sidfont Visualizer &amp; Tester workspace.</summary>
public sealed partial class SidFontViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private static IBrush ResolveThemeBrush(string key, string fallbackHex)
        => Avalonia.Application.Current is { } app
           && Avalonia.Controls.ResourceNodeExtensions.TryFindResource(app, key, out var res)
           && res is IBrush b
            ? b
            : new SolidColorBrush(Color.Parse(fallbackHex));

    private static IBrush LossGreen => ResolveThemeBrush("OkBrush", "#16A36A");
    private static IBrush LossAmber => ResolveThemeBrush("WarnBrush", "#C98A06");
    private static IBrush LossRed => ResolveThemeBrush("ErrorBrush", "#D63A3F");
    private static IBrush MutedBorder => ResolveThemeBrush("LineStrongBrush", "#BFC6D2");
    private static IBrush SelectedBorder => ResolveThemeBrush("AccentBrush", "#D97706");
    private static IBrush PrunedBrush => ResolveThemeBrush("TextMutedBrush", "#7B8494");

    private static bool IsPercussionEntry(SidFontEntryItem entry) =>
        entry.Entry.GmPercNote is not null || string.Equals(entry.Category, "Drums", StringComparison.OrdinalIgnoreCase);

    private static IBrush GetLossBrush(float loss, bool isPerc) => isPerc
        ? (loss <= 1.30f ? LossGreen : loss <= 2.20f ? LossAmber : LossRed)
        : (loss <= 0.20f ? LossGreen : loss <= 0.45f ? LossAmber : LossRed);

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
    public ObservableCollection<SidFontMatrixCell> SamplerMatrixCells { get; } = [];
    public ObservableCollection<SidFontTierCardItem> TierCards { get; } = [];
    public ObservableCollection<SidFontLayerInspectorItem> LayerDetails { get; } = [];
    private bool _suppressCellRefresh;

    public string[] RegisterOptions { get; } = ["low", "mid", "high"];
    public string[] DurationOptions { get; } = ["short", "long"];
    public string[] VelocityOptions { get; } = ["soft", "mid", "hard"];
    public string[] ArticulationOptions { get; } = ["retrigger", "legato"];

    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _hasPacks;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _errorMessage = "";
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
    [ObservableProperty] private bool _isExpandedDiagnostics;
    [ObservableProperty] private SidFontVisualRecord? _referenceVisual;
    [ObservableProperty] private SidFontVisualRecord? _liveSidVisual;

    public event Action? VisualsUpdated;

    public SidFontViewModel(ProjectSession session)
    {
        _session = session;
        TryAutoLoadKnownSidFonts();
    }

    public bool HasActiveEntry => SelectedEntry is not null;
    public bool HasActiveTier => ActiveTier is not null;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool CanAuditionSf2 => SelectedEntry is not null && !string.IsNullOrWhiteSpace(ResolveSf2Path());

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    private string? ResolveSf2Path()
    {
        if (!string.IsNullOrWhiteSpace(_session.SoundFontPath) && File.Exists(_session.SoundFontPath))
            return _session.SoundFontPath;
        const string fallback = @"C:\C64\SoundFonts\MuseScore_General.sf2";
        return File.Exists(fallback) ? fallback : null;
    }

    partial void OnSearchQueryChanged(string value) => RebuildCategoryBrowser();

    partial void OnSelectedEntryChanged(SidFontEntryItem? value)
    {
        OnPropertyChanged(nameof(HasActiveEntry));
        OnPropertyChanged(nameof(CanAuditionSf2));
        RefreshActiveCellAndTiers();
    }

    partial void OnSelectedRegisterIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }
    partial void OnSelectedDurationIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }
    partial void OnSelectedVelocityIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }
    partial void OnSelectedArticulationIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }

    public void SelectSamplerQuad(int registerIndex, int velocityIndex, int durationIndex, int articulationIndex, bool audition = false)
    {
        _suppressCellRefresh = true;
        SelectedRegisterIndex = Math.Clamp(registerIndex, 0, RegisterOptions.Length - 1);
        SelectedVelocityIndex = Math.Clamp(velocityIndex, 0, VelocityOptions.Length - 1);
        SelectedDurationIndex = Math.Clamp(durationIndex, 0, DurationOptions.Length - 1);
        SelectedArticulationIndex = Math.Clamp(articulationIndex, 0, ArticulationOptions.Length - 1);
        _suppressCellRefresh = false;
        RefreshActiveCellAndTiers();
        if (audition)
            AuditionSingleNote();
    }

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
            ErrorMessage = "";
            StatusMessage = $"{Path.GetFileName(path)} geladen ({pack.Bank.Entries.Count} Instrumente, {pack.Visuals.Count} Visuals).";
            RebuildCategoryBrowser();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{Path.GetFileName(path)}: {ex.Message}";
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
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
        int ms = SelectedEntry?.Pack.Manifest.Multispeed ?? 1;
        var pcm = SidFontAuditionService.RenderStereoNote(tier, pitch, gate, vel, ms);
        _audition.PlayStereoPcm(pcm);
    }

    public void AuditionSf2Reference()
    {
        var sf2 = ResolveSf2Path();
        if (SelectedEntry is not { } item || string.IsNullOrWhiteSpace(sf2)) return;
        bool isPerc = item.Entry.GmPercNote is not null;
        int progOrPerc = item.Entry.GmPercNote ?? item.Entry.GmProgram ?? 0;
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        var mono = SidFontRenderer.RenderSf2ReferenceMono(sf2, progOrPerc, isPerc, pitch, gate);
        if (mono.Length > 0)
            _audition.PlayStereoPcm(SidFontRenderer.MonoToStereo(mono));
    }

    public void AuditionAbCompare()
    {
        if (ActiveTier is not { } tier || SelectedEntry is not { } item) return;
        var sf2 = ResolveSf2Path();
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
        int ms = item.Pack.Manifest.Multispeed;

        var sidStereo = SidFontAuditionService.RenderStereoNote(tier, pitch, gate, vel, ms);
        if (string.IsNullOrWhiteSpace(sf2))
        {
            _audition.PlayStereoPcm(sidStereo);
            return;
        }
        bool isPerc = item.Entry.GmPercNote is not null;
        int progOrPerc = item.Entry.GmPercNote ?? item.Entry.GmProgram ?? 0;
        var sf2Mono = SidFontRenderer.RenderSf2ReferenceMono(sf2, progOrPerc, isPerc, pitch, gate);
        var sf2Stereo = SidFontRenderer.MonoToStereo(sf2Mono);
        var ab = SidFontRenderer.ConcatStereoWithGap(sf2Stereo, sidStereo, gapSec: 0.22f);
        _audition.PlayStereoPcm(ab);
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

    public async void AuditionTestMelody()
    {
        if (ActiveTier is not { } tier) return;
        int root = ResolveAuditPitch();
        float vel = ResolveAuditVelocity();
        int ms = SelectedEntry?.Pack.Manifest.Multispeed ?? 1;
        bool isPerc = SelectedEntry?.Entry.GmPercNote is not null;

        // Clamp melodic root so 3-voice bass (root - 12) and high melody (root + 12) stay in a musical range
        if (!isPerc)
            root = Math.Clamp(root, 48, 72);

        List<(int Pitch, float StartSec, float GateSec, float Vel)> notes;
        if (isPerc)
        {
            notes =
            [
                // 1V: steady pulse
                (root, 0.00f, 0.16f, vel), (root, 0.34f, 0.16f, vel * 0.85f), (root, 0.68f, 0.16f, vel), (root, 1.02f, 0.16f, vel * 0.85f),
                // 2V: syncopated double hits
                (root, 1.50f, 0.14f, vel), (root, 1.68f, 0.12f, vel * 0.72f), (root, 2.02f, 0.14f, vel), (root, 2.20f, 0.12f, vel * 0.78f),
                // 3V: dense roll + accent
                (root, 2.65f, 0.10f, vel * 0.7f), (root, 2.78f, 0.10f, vel * 0.82f), (root, 2.91f, 0.10f, vel * 0.92f), (root, 3.05f, 0.24f, vel),
            ];
        }
        else
        {
            notes =
            [
                // Part 1: 1-voice solo phrase (0.00s - 1.36s)
                (root,     0.00f, 0.28f, vel),
                (root + 2, 0.32f, 0.28f, vel * 0.92f),
                (root + 4, 0.64f, 0.28f, vel * 0.95f),
                (root + 7, 0.96f, 0.42f, vel),

                // Part 2: 2-voice harmony in thirds/sixths (1.56s - 2.96s)
                (root + 7, 1.56f, 0.30f, vel),        (root + 4, 1.56f, 0.30f, vel * 0.82f),
                (root + 5, 1.90f, 0.30f, vel * 0.95f),(root + 2, 1.90f, 0.30f, vel * 0.80f),
                (root + 4, 2.24f, 0.30f, vel * 0.95f),(root,     2.24f, 0.30f, vel * 0.82f),
                (root + 2, 2.58f, 0.40f, vel * 0.92f),(root - 3, 2.58f, 0.40f, vel * 0.78f),

                // Part 3: 3-voice polyphonic cadence I -> IV -> V -> I (3.16s - 4.88s)
                (root - 12, 3.16f, 0.36f, vel * 0.82f), (root + 4, 3.16f, 0.36f, vel * 0.80f), (root + 7, 3.16f, 0.36f, vel * 0.95f),
                (root - 7,  3.56f, 0.36f, vel * 0.82f), (root + 5, 3.56f, 0.36f, vel * 0.80f), (root + 9, 3.56f, 0.36f, vel * 0.95f),
                (root - 5,  3.96f, 0.36f, vel * 0.84f), (root + 2, 3.96f, 0.36f, vel * 0.80f), (root + 7, 3.96f, 0.36f, vel * 0.96f),
                (root - 12, 4.36f, 0.72f, vel * 0.85f), (root + 4, 4.36f, 0.72f, vel * 0.82f), (root + 12,4.36f, 0.72f, vel),
            ];
        }

        var pcm = await Task.Run(() => SidFontAuditionService.RenderStereoSequence(tier, notes, ms));
        if (ReferenceEquals(ActiveTier, tier))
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
            SamplerMatrixCells.Clear();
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

        RebuildSamplerMatrix(item.Entry.Cells, IsPercussionEntry(item));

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

    private void RebuildSamplerMatrix(List<SidFontCell> cells, bool isPerc)
    {
        SamplerMatrixCells.Clear();
        // Outer 3x3: Rows = Hard (2) -> Mid (1) -> Soft (0); Cols = Low (0) -> Mid (1) -> High (2)
        // Inner 2x2 per cell: [0]=Short/Retrig, [1]=Long/Retrig, [2]=Short/Legato, [3]=Long/Legato
        int[] velOrder = [2, 1, 0];
        (int DurIdx, int ArtIdx, string ShortTag)[] quadOrder =
        [
            (0, 0, "SR"),
            (1, 0, "LR"),
            (0, 1, "SL"),
            (1, 1, "LL"),
        ];

        foreach (int vi in velOrder)
        {
            string vel = VelocityOptions[vi];
            for (int ri = 0; ri < RegisterOptions.Length; ri++)
            {
                string reg = RegisterOptions[ri];
                var quads = new List<SidFontQuadCell>(4);
                bool hasAnyExact = false;
                bool hasSelected = false;

                foreach (var (di, ai, _) in quadOrder)
                {
                    string dur = DurationOptions[di];
                    string art = ArticulationOptions[ai];
                    bool isSel = ri == SelectedRegisterIndex
                              && vi == SelectedVelocityIndex
                              && di == SelectedDurationIndex
                              && ai == SelectedArticulationIndex;
                    if (isSel) hasSelected = true;

                    var exact = cells.FirstOrDefault(c =>
                        (c.Register == reg || c.Register == "any") &&
                        (c.Duration == dur || c.Duration == "any") &&
                        c.VelocityBand == vel &&
                        c.Articulation == art);

                    if (exact is not null)
                    {
                        hasAnyExact = true;
                        float bestLoss = exact.Tiers.Count > 0 ? exact.Tiers.Min(t => t.Loss) : 0f;
                        IBrush accent = GetLossBrush(bestLoss, isPerc);
                        string tip = $"{reg} / {dur} / {vel} / {art}  ·  {exact.Tiers.Count} Tiers  ·  Loss {bestLoss:F3} (Doppelklick: Anspielen)";
                        quads.Add(new SidFontQuadCell(
                            ri, vi, di, ai, true, isSel,
                            $"{exact.Tiers.Count}T · {bestLoss:F2}", tip,
                            accent, isSel ? SelectedBorder : MutedBorder, 1.0));
                    }
                    else
                    {
                        var fb = FindBestMatchingCell(cells, reg, dur, vel, art);
                        string tip = fb is not null
                            ? $"{reg} / {dur} / {vel} / {art}  (Fallback → {fb.Register}/{fb.Duration}/{fb.VelocityBand}/{fb.Articulation})"
                            : $"{reg} / {dur} / {vel} / {art}  (keine Zelle)";
                        quads.Add(new SidFontQuadCell(
                            ri, vi, di, ai, false, isSel,
                            "·", tip,
                            PrunedBrush, isSel ? SelectedBorder : MutedBorder, 0.45));
                    }
                }

                SamplerMatrixCells.Add(new SidFontMatrixCell(ri, vi, hasAnyExact, hasSelected, quads));
            }
        }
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
                : GetLossBrush(loss, IsPercussionEntry(entryItem));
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
                string adsr = g is not null ? FormatAdsrDetailed(g.Ad, g.Sr, g.FirstWave, g.GateTimer) : "—";
                string pulse = g is not null
                    ? $"Pulsbreite {g.PtInit * 100.0 / 4095.0:F0}% (${g.PtInit:X3})  ·  PWM-Attack {g.PtAttTicks}f/{g.PtAttDelta}  ·  PWM-LFO {g.PtLfoTicks}f / Speed {g.PtLfoSpeed}"
                    : "—";
                string flt = l.Filter is { Enabled: > 0 } f
                    ? $"{FormatFilterMode(f.Mode)}  ·  Cutoff {f.Cutoff * 100 / 255}% (${f.Cutoff:X2})  ·  Resonanz {f.Res}/15  ·  Env {f.EnvStart} / {f.EnvTicks}f"
                    : "Kein Filter (Dry-Signal)";
                string dv = $"MOS {l.Chip}  ·  Detune {l.DetuneCents:+0.0;-0.0;0.0} Cent  ·  Lautstärke {l.LayerVol}/15 ($D418=${l.LayerVol:X1})";
                string wtStr = g is not null && g.WtRows.Count > 0
                    ? string.Join("  →  ", g.WtRows.Select((r, idx) => $"{idx:D2}: {FormatWtStep(r.Wave, r.Note)}"))
                    : "Keine Wavetable-Schritte";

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
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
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
        string reg = ActiveCell?.Register ?? RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        return reg switch { "low" => 48, "high" => 79, _ => 60 }; // C3 / C4 / G5
    }

    private float ResolveAuditGateSec()
    {
        string dur = ActiveCell?.Duration ?? DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        return dur == "short" ? 0.18f : 1.00f;
    }

    private float ResolveAuditVelocity()
    {
        string vel = ActiveCell?.VelocityBand ?? VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        return vel switch { "soft" => 0.45f, "hard" => 1.0f, _ => 0.78f };
    }

    private static readonly string[] AttackMs = ["2ms", "8ms", "16ms", "24ms", "38ms", "56ms", "68ms", "80ms", "100ms", "250ms", "500ms", "800ms", "1s", "3s", "5s", "8s"];
    private static readonly string[] DecayRelMs = ["6ms", "24ms", "48ms", "72ms", "114ms", "168ms", "204ms", "240ms", "300ms", "750ms", "1.5s", "2.4s", "3s", "9s", "15s", "24s"];

    private static string FormatAdsrDetailed(byte ad, byte sr, byte fw, byte gt)
    {
        int a = (ad >> 4) & 0x0F, d = ad & 0x0F;
        int s = (sr >> 4) & 0x0F, r = sr & 0x0F;
        return $"Attack {AttackMs[a]} (${a:X})  ·  Decay {DecayRelMs[d]} (${d:X})  ·  Sustain {s * 100 / 15}% (${s:X})  ·  Release {DecayRelMs[r]} (${r:X})";
    }

    private static string FormatWtStep(byte wave, byte note)
    {
        if (wave is >= 0x01 and <= 0x0F) return $"Halten {wave}f";
        if (wave >= 0xF0) return $"Steuerung ${wave:X2}/{note:X2}";
        int hi = (wave >> 4) & 0x0F;
        var w = new List<string>(3);
        if ((hi & 1) != 0) w.Add("Dreieck");
        if ((hi & 2) != 0) w.Add("Säge");
        if ((hi & 4) != 0) w.Add("Puls");
        if ((hi & 8) != 0) w.Add("Rauschen");
        string ws = w.Count > 0 ? string.Join("+", w) : $"${wave:X2}";
        string ns = note == 0x80 ? "halten" : note == 0x00 ? "+0 HT" : $"${note:X2}";
        return $"{ws} ({ns})";
    }

    private static string FormatFilterMode(byte mode)
    {
        int bits = mode >= 0x10 ? (mode >> 4) & 0x07 : mode & 0x07;
        var parts = new List<string>(3);
        if ((bits & 1) != 0) parts.Add("Tiefpass LP");
        if ((bits & 2) != 0) parts.Add("Bandpass BP");
        if ((bits & 4) != 0) parts.Add("Hochpass HP");
        return parts.Count > 0 ? $"{string.Join(" + ", parts)} (${mode:X2})" : $"Filter ${mode:X2}";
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
