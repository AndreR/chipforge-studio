using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.ViewModels;

public sealed partial class ForgeViewModel
{
    public ObservableCollection<ForgeGmPickerItemVm> FilteredGmPickerItems { get; } = [];
    private readonly List<ForgeGmPickerItemVm> _allGmPickerItems = [];
    private bool _suppressPickerSync;

    [ObservableProperty] private bool _isGmPickerOpen;
    [ObservableProperty] private string _gmPickerSearch = "";

    public string GmPickerTitle => (!IncludeMelodic && !IncludeCombos && IncludeDrums)
        ? Loc.Instance["ForgeGmPickerDrumsTitle"]
        : ((!IncludeMelodic && IncludeCombos)
            ? Loc.Instance["ForgeGmPickerCombosTitle"]
            : Loc.Instance["ForgeGmPickerMelodicTitle"]);

    partial void OnIsGmPickerOpenChanged(bool value)
    {
        if (value) RebuildGmPickerItems();
    }

    partial void OnGmPickerSearchChanged(string value) => FilterGmPickerItems();

    private void RebuildGmPickerItems()
    {
        _allGmPickerItems.Clear();
        bool drumsOnly = !IncludeMelodic && !IncludeCombos && IncludeDrums;
        if (drumsOnly)
        {
            for (int n = SidFontGmCatalog.MinPercNote; n <= SidFontGmCatalog.MaxPercNote; n++)
            {
                _allGmPickerItems.Add(new ForgeGmPickerItemVm
                {
                    Number = n,
                    Name = SidFontGmCatalog.GetPercussionName(n),
                    Category = "Drums",
                    IsDrum = true,
                });
            }
        }
        else
        {
            if (IncludeCombos)
            {
                var seenCombos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in _tiles)
                {
                    if (t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase) && seenCombos.Add(t.EntryId))
                    {
                        _allGmPickerItems.Add(new ForgeGmPickerItemVm
                        {
                            ComboId = t.EntryId,
                            Name = string.IsNullOrWhiteSpace(t.EntryName) ? t.EntryId : t.EntryName,
                            Category = "Combo",
                            IsDrum = false,
                        });
                    }
                }
            }
            if (IncludeMelodic || !IncludeCombos)
            {
                for (int p = 0; p < 128; p++)
                {
                    _allGmPickerItems.Add(new ForgeGmPickerItemVm
                    {
                        Number = p,
                        Name = SidFontGmCatalog.GetMelodicName(p),
                        Category = SidFontCategories.ForGmProgram(p),
                        IsDrum = false,
                    });
                }
            }
        }
        SyncGmPickerSelectionFromText();
        FilterGmPickerItems();
    }

    private void SyncGmPickerSelectionFromText()
    {
        bool drumsOnly = !IncludeMelodic && !IncludeCombos && IncludeDrums;
        if (drumsOnly)
        {
            int[]? parsed = ParseRangeFilter(ProgramFilterText, SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote);
            HashSet<int> selected = parsed is not null ? [.. parsed] : [];
            foreach (var item in _allGmPickerItems)
                item.IsSelected = selected.Contains(item.Number);
            return;
        }

        var (parsedProgs, parsedCombos) = ParseMelodicAndComboFilter(ProgramFilterText);
        HashSet<int> selectedProgs = parsedProgs is not null ? [.. parsedProgs] : [];
        HashSet<string>? selectedCombos = parsedCombos is not null
            ? new(parsedCombos, StringComparer.OrdinalIgnoreCase)
            : null;
        bool selectAllCombos = !string.IsNullOrWhiteSpace(ProgramFilterText) && parsedCombos is null;
        foreach (var item in _allGmPickerItems)
        {
            item.IsSelected = item.IsCombo
                ? (selectAllCombos || (selectedCombos is not null && selectedCombos.Contains(item.ComboId!)))
                : selectedProgs.Contains(item.Number);
        }
    }

    private void FilterGmPickerItems()
    {
        FilteredGmPickerItems.Clear();
        string q = (GmPickerSearch ?? "").Trim();
        foreach (var item in _allGmPickerItems)
        {
            if (q.Length == 0
                || item.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredGmPickerItems.Add(item);
            }
        }
    }

    public void ToggleGmPickerItem(ForgeGmPickerItemVm item)
    {
        item.IsSelected = !item.IsSelected;
        var nums = _allGmPickerItems.Where(x => !x.IsCombo && x.IsSelected).Select(x => x.Number).OrderBy(x => x).ToList();
        var combos = _allGmPickerItems.Where(x => x.IsCombo && x.IsSelected).Select(x => x.ComboId!).ToList();
        _suppressPickerSync = true;
        try
        {
            ProgramFilterText = FormatSelectionTokens(nums, combos);
        }
        finally
        {
            _suppressPickerSync = false;
        }
    }

    [RelayCommand]
    private void ClearGmPickerSelection()
    {
        _suppressPickerSync = true;
        try
        {
            foreach (var item in _allGmPickerItems) item.IsSelected = false;
            ProgramFilterText = "";
        }
        finally
        {
            _suppressPickerSync = false;
        }
    }

    [RelayCommand]
    private void SelectInBankInGmPicker()
    {
        bool drumsOnly = !IncludeMelodic && !IncludeCombos && IncludeDrums;
        var inBank = new SortedSet<int>();
        var combosInBank = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _tiles)
        {
            if (drumsOnly)
            {
                if (t.IsDrum && (t.GmNumber ?? TryParseGmNumber(t.EntryId)) is int dn)
                    inBank.Add(dn);
            }
            else if (!t.IsDrum)
            {
                if (t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase))
                {
                    if (IncludeCombos)
                        combosInBank.Add(t.EntryId);
                }
                else if (IncludeMelodic && (t.GmNumber ?? TryParseGmNumber(t.EntryId)) is int mn)
                {
                    inBank.Add(mn);
                }
            }
        }
        _suppressPickerSync = true;
        try
        {
            foreach (var item in _allGmPickerItems)
            {
                item.IsSelected = item.IsCombo
                    ? combosInBank.Contains(item.ComboId!)
                    : inBank.Contains(item.Number);
            }
            ProgramFilterText = FormatSelectionTokens([.. inBank], [.. combosInBank.OrderBy(c => c, StringComparer.OrdinalIgnoreCase)]);
        }
        finally
        {
            _suppressPickerSync = false;
        }
    }

    private static string FormatSelectionTokens(IReadOnlyList<int> sortedNums, IReadOnlyList<string> combos)
    {
        string numPart = FormatCompactRanges(sortedNums);
        if (combos.Count == 0) return numPart;
        string comboPart = string.Join(", ", combos);
        return string.IsNullOrEmpty(numPart) ? comboPart : $"{numPart}, {comboPart}";
    }

    private (int[]? Progs, string[]? ComboIds) ParseMelodicAndComboFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        var progSet = new SortedSet<int>();
        var comboSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool allCombos = false;

        foreach (var rawPart in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string part = rawPart.Trim();
            if (part.Length == 0) continue;

            if (part.Equals("combo", StringComparison.OrdinalIgnoreCase)
                || part.Equals("combos", StringComparison.OrdinalIgnoreCase)
                || part.Equals("cmb", StringComparison.OrdinalIgnoreCase))
            {
                allCombos = true;
                continue;
            }

            if (part.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                || part.StartsWith("gm_", StringComparison.OrdinalIgnoreCase))
            {
                string cid = part.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                    ? part
                    : $"combo:{part}";
                comboSet.Add(cid);
                continue;
            }

            int dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out int a) && int.TryParse(part[(dash + 1)..], out int b))
            {
                int lo = Math.Clamp(Math.Min(a, b), 0, 127);
                int hi = Math.Clamp(Math.Max(a, b), 0, 127);
                for (int p = lo; p <= hi; p++) progSet.Add(p);
            }
            else if (int.TryParse(part, out int single) && single >= 0 && single <= 127)
            {
                progSet.Add(single);
            }
            else
            {
                // Match combo by partial name if user typed text
                foreach (var t in _tiles)
                {
                    if (t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                        && (t.EntryId.Contains(part, StringComparison.OrdinalIgnoreCase)
                            || t.EntryName.Contains(part, StringComparison.OrdinalIgnoreCase)))
                    {
                        comboSet.Add(t.EntryId);
                    }
                }
            }
        }

        return ([.. progSet], allCombos ? null : [.. comboSet]);
    }

    private static string FormatCompactRanges(IReadOnlyList<int> sorted)
    {
        if (sorted.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        int start = sorted[0], prev = sorted[0];
        void Flush()
        {
            if (sb.Length > 0) sb.Append(',');
            if (start == prev) sb.Append(start);
            else sb.Append(start).Append('-').Append(prev);
        }
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == prev + 1) prev = sorted[i];
            else { Flush(); start = prev = sorted[i]; }
        }
        Flush();
        return sb.ToString();
    }

    private static int? TryParseGmNumber(string? entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return null;
        int colon = entryId.IndexOf(':');
        return colon >= 0 && int.TryParse(entryId.AsSpan(colon + 1), out int n) ? n : null;
    }

    private static int[]? ParseRangeFilter(string? raw, int minVal, int maxVal)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new SortedSet<int>();
        foreach (var part in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out int a) && int.TryParse(part[(dash + 1)..], out int b))
            {
                int lo = Math.Clamp(Math.Min(a, b), minVal, maxVal);
                int hi = Math.Clamp(Math.Max(a, b), minVal, maxVal);
                for (int p = lo; p <= hi; p++) set.Add(p);
            }
            else if (int.TryParse(part, out int single) && single >= minVal && single <= maxVal)
            {
                set.Add(single);
            }
        }
        return [.. set];
    }
}
