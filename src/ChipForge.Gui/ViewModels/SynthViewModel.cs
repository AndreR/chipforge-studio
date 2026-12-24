using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed class InstrumentItem(
    InstrumentDef Def,
    InstrumentVariantRule? Rule = null,
    bool IsGroupChild = false,
    bool IsGroupHeader = false,
    int GroupVariantCount = 1,
    bool IsCollapsed = false,
    int GroupKey = 0,
    bool IsSubLayer = false) : ObservableObject
{
    public InstrumentDef Def { get; } = Def;
    public InstrumentVariantRule? Rule { get; } = Rule;
    public bool IsGroupChild { get; } = IsGroupChild;
    public bool IsGroupHeader { get; } = IsGroupHeader;
    public int GroupVariantCount { get; } = GroupVariantCount;
    public bool IsCollapsed { get; } = IsCollapsed;
    public int GroupKey { get; } = GroupKey;
    public bool IsSubLayer { get; } = IsSubLayer;

    public int Id => Def.Id;
    public string IdText => IsGroupChild ? $"↳ #{Def.Id:D2}" : $"#{Def.Id:D2}";
    public string Name => Def.Name;
    public string AdsrText => $"{Def.Ad:X2}·{Def.Sr:X2}";
    public string VariantBadge => IsSubLayer
        ? "Layer"
        : (Rule is { } r && (IsGroupChild || IsGroupHeader) ? r.FormatBadge() : "");
    public bool HasVariantBadge => !string.IsNullOrEmpty(VariantBadge);
    public double LeftIndent => IsGroupChild ? 14.0 : 0.0;
    public Avalonia.Thickness LeftIndentMargin => new(LeftIndent, 0, 0, 0);
    public bool ShowGroupExpander => IsGroupHeader && GroupVariantCount > 1;
    public string GroupExpanderLabel => $"{(IsCollapsed ? "▸" : "▾")} {GroupVariantCount}×";

    internal void NotifyAdsrChanged() => OnPropertyChanged(nameof(AdsrText));
}

/// <summary>Shared base view-model for 2-byte SID table rows (WTBL, PTBL, FTBL, STBL).</summary>
public abstract partial class SynthTableRowVmBase : ObservableObject
{
    private byte _byte1;
    private byte _byte2;
    private string _byte1Hex;
    private string _byte2Hex;

    protected SynthTableRowVmBase(SynthViewModel owner, int index, byte byte1, byte byte2)
    {
        Owner = owner;
        Index = index;
        _byte1 = byte1;
        _byte2 = byte2;
        _byte1Hex = $"{byte1:X2}";
        _byte2Hex = $"{byte2:X2}";
    }

    protected SynthViewModel Owner { get; }
    public int Index { get; }
    public string IndexText => $"{Index + 1:D2}";
    protected byte Byte1Core => _byte1;
    protected byte Byte2Core => _byte2;
    protected string Byte1HexCore => _byte1Hex;
    protected string Byte2HexCore => _byte2Hex;

    protected abstract int OwnerRowCount { get; }
    protected virtual int MinRowCount => 0;
    protected abstract string Byte1HexPropertyName { get; }
    protected abstract string Byte2HexPropertyName { get; }
    protected abstract string TableCoalescePrefix { get; }

    public bool CanMoveUp => Index > 0;
    public bool CanMoveDown => Index + 1 < OwnerRowCount;
    public bool CanDelete => OwnerRowCount > MinRowCount;
    [ObservableProperty] private bool _isLoopTarget;

    protected void SetByte1HexCore(string? value, string propName)
        => SetProperty(ref _byte1Hex, value ?? "", propName);

    protected void SetByte2HexCore(string? value, string propName)
        => SetProperty(ref _byte2Hex, value ?? "", propName);

    internal void CommitByte1Hex() => CommitHexCore(isByte1: true);
    internal void CommitByte2Hex() => CommitHexCore(isByte1: false);

    private void CommitHexCore(bool isByte1)
    {
        string raw = isByte1 ? _byte1Hex : _byte2Hex;
        byte current = isByte1 ? _byte1 : _byte2;
        if (SynthViewModel.TryParseHexByte(raw, out byte parsed) && parsed != current)
        {
            if (isByte1) _byte1 = parsed;
            else _byte2 = parsed;
            OnBytesCommitted(byte1Changed: isByte1, byte2Changed: !isByte1);
            CommitOwnerTable($"{TableCoalescePrefix}:{Index}:{(isByte1 ? "1" : "2")}");
        }

        string normalized = $"{(isByte1 ? _byte1 : _byte2):X2}";
        if (isByte1)
        {
            _byte1Hex = normalized;
            OnPropertyChanged(Byte1HexPropertyName);
        }
        else
        {
            _byte2Hex = normalized;
            OnPropertyChanged(Byte2HexPropertyName);
        }
    }

    protected bool UpdateByteFromSelector(bool isByte1, byte newValue, string selectorPropertyName)
    {
        byte current = isByte1 ? _byte1 : _byte2;
        if (newValue == current)
            return false;

        if (isByte1)
        {
            _byte1 = newValue;
            _byte1Hex = $"{newValue:X2}";
            OnPropertyChanged(Byte1HexPropertyName);
        }
        else
        {
            _byte2 = newValue;
            _byte2Hex = $"{newValue:X2}";
            OnPropertyChanged(Byte2HexPropertyName);
        }

        OnPropertyChanged(selectorPropertyName);
        OnBytesCommitted(byte1Changed: isByte1, byte2Changed: !isByte1);
        CommitOwnerTable(coalesceKey: null);
        return true;
    }

    protected abstract void OnBytesCommitted(bool byte1Changed, bool byte2Changed);
    protected abstract void CommitOwnerTable(string? coalesceKey);

    internal void RefreshNav()
    {
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        OnPropertyChanged(nameof(CanDelete));
    }
}

/// <summary>Shared base view-model for modulation table rows (PTBL, FTBL, STBL) with Left/Right hex bytes.</summary>
public abstract class ModTableRowVmBase : SynthTableRowVmBase
{
    protected ModTableRowVmBase(SynthViewModel owner, int index, byte left, byte right)
        : base(owner, index, left, right)
    {
    }

    public byte Left => Byte1Core;
    public byte Right => Byte2Core;

    protected override string Byte1HexPropertyName => nameof(LeftHex);
    protected override string Byte2HexPropertyName => nameof(RightHex);

    public string LeftHex
    {
        get => Byte1HexCore;
        set => SetByte1HexCore(value, nameof(LeftHex));
    }

    public string RightHex
    {
        get => Byte2HexCore;
        set => SetByte2HexCore(value, nameof(RightHex));
    }

    public void CommitLeftHex() => CommitByte1Hex();
    public void CommitRightHex() => CommitByte2Hex();

    public abstract string DecodedSummary { get; }

    protected override void OnBytesCommitted(bool byte1Changed, bool byte2Changed)
    {
        if (byte1Changed) OnPropertyChanged(nameof(Left));
        if (byte2Changed) OnPropertyChanged(nameof(Right));
        OnPropertyChanged(nameof(DecodedSummary));
    }
}

/// <summary>One row of the wavetable / arpeggio sequencer.</summary>
public sealed class WtStepVm : SynthTableRowVmBase
{
    public WtStepVm(SynthViewModel owner, int index, byte wave, byte note)
        : base(owner, index, wave, note)
    {
        WaveChoices = SynthViewModel.WaveChoices.ToList();
        EnsureWaveChoice(wave, notify: false);
        NoteChoices = BuildNoteChoicesForWave(wave, note);
        EnsureNoteChoice(note, notify: false);
    }

    public List<(string Label, byte Wave)> WaveChoices { get; }
    public List<(string Label, byte Note)> NoteChoices { get; private set; }
    public List<string> WaveLabels => WaveChoices.Select(w => w.Label).ToList();
    public List<string> NoteLabels => NoteChoices.Select(n => n.Label).ToList();
    public byte Wave => Byte1Core;
    public byte Note => Byte2Core;

    protected override int OwnerRowCount => Owner.WtSteps.Count;
    protected override int MinRowCount => 1;
    protected override string Byte1HexPropertyName => nameof(WaveHex);
    protected override string Byte2HexPropertyName => nameof(NoteHex);
    protected override string TableCoalescePrefix => "wt";

    public string WaveHex
    {
        get => Byte1HexCore;
        set => SetByte1HexCore(value, nameof(WaveHex));
    }

    public string NoteHex
    {
        get => Byte2HexCore;
        set => SetByte2HexCore(value, nameof(NoteHex));
    }

    public void CommitWaveHex() => CommitByte1Hex();
    public void CommitNoteHex() => CommitByte2Hex();

    public int WaveIndex
    {
        get => WaveChoices.FindIndex(w => w.Wave == Wave);
        set
        {
            if (value < 0 || value >= WaveChoices.Count) return;
            UpdateByteFromSelector(isByte1: true, WaveChoices[value].Wave, nameof(WaveIndex));
        }
    }

    public int NoteIndex
    {
        get => NoteChoices.FindIndex(n => n.Note == Note);
        set
        {
            if (value < 0 || value >= NoteChoices.Count) return;
            UpdateByteFromSelector(isByte1: false, NoteChoices[value].Note, nameof(NoteIndex));
        }
    }

    protected override void OnBytesCommitted(bool byte1Changed, bool byte2Changed)
    {
        if (byte1Changed)
        {
            EnsureWaveChoice(Wave, notify: true);
            NoteChoices = BuildNoteChoicesForWave(Wave, Note);
            EnsureNoteChoice(Note, notify: false);
            OnPropertyChanged(nameof(Wave));
            OnPropertyChanged(nameof(WaveIndex));
            OnPropertyChanged(nameof(NoteLabels));
            OnPropertyChanged(nameof(NoteIndex));
        }
        else if (byte2Changed)
        {
            bool isCmd = IsCommandWave(Wave);
            if (isCmd)
                NoteChoices = BuildNoteChoicesForWave(Wave, Note);
            EnsureNoteChoice(Note, notify: !isCmd);
            OnPropertyChanged(nameof(Note));
            if (isCmd)
                OnPropertyChanged(nameof(NoteLabels));
            OnPropertyChanged(nameof(NoteIndex));
        }
    }

    private static bool IsCommandWave(byte wave) => wave is >= 0xF1 and <= 0xFE;

    private static List<(string Label, byte Note)> BuildNoteChoicesForWave(byte wave, byte note)
    {
        if (!IsCommandWave(wave))
            return SynthViewModel.NoteChoices.ToList();

        return [(FormatCommandArg(wave, note), note)];
    }

    private static string FormatCommandArg(byte wave, byte arg) => wave switch
    {
        0xF5 => $"A={(arg >> 4) & 0xF:X1} D={arg & 0xF:X1} (${arg:X2})",
        0xF6 => $"S={(arg >> 4) & 0xF:X1} R={arg & 0xF:X1} (${arg:X2})",
        0xF7 => $"{FormatWaveByte(arg)} (${arg:X2})",
        0xF8 => $"→ #{arg:D2} (${arg:X2})",
        0xF9 or 0xFA => $"Ptr ${arg:X2}",
        0xFB => $"Mask ${arg:X2}",
        0xFC => $"Cut ${arg:X2}",
        0xFD => $"Vol {arg & 0xF} (${arg:X2})",
        0xFE => $"⏹ (${arg:X2})",
        0xF1 or 0xF2 or 0xF3 or 0xF4 => $"ST ${arg:X2}",
        _ => Loc.Format("SynthWtRaw", $"{arg:X2}"),
    };

    private static string FormatWaveByte(byte w)
    {
        var parts = new List<string>(6);
        if ((w & 0x10) != 0) parts.Add("TRI");
        if ((w & 0x20) != 0) parts.Add("SAW");
        if ((w & 0x40) != 0) parts.Add("PUL");
        if ((w & 0x80) != 0) parts.Add("NOI");
        if ((w & 0x08) != 0) parts.Add("TST");
        if ((w & 0x04) != 0) parts.Add("RNG");
        if ((w & 0x02) != 0) parts.Add("SYN");
        if ((w & 0x01) != 0) parts.Add("GAT");
        return parts.Count > 0 ? string.Join("+", parts) : $"${w:X2}";
    }

    protected override void CommitOwnerTable(string? coalesceKey) => Owner.CommitSteps(coalesceKey);

    private void EnsureWaveChoice(byte wave, bool notify)
    {
        if (WaveChoices.Any(w => w.Wave == wave)) return;
        WaveChoices.Add((Loc.Format("SynthWtSpecial", $"{wave:X2}"), wave));
        if (notify) OnPropertyChanged(nameof(WaveLabels));
    }

    private void EnsureNoteChoice(byte note, bool notify)
    {
        if (NoteChoices.Any(n => n.Note == note)) return;
        NoteChoices.Add((IsCommandWave(Wave) ? FormatCommandArg(Wave, note) : Loc.Format("SynthWtRaw", $"{note:X2}"), note));
        if (notify) OnPropertyChanged(nameof(NoteLabels));
    }
}

/// <summary>One row of the GoatTracker 2 Pulse Table (PTBL) editor.</summary>
public sealed class PtStepVm : ModTableRowVmBase
{
    public PtStepVm(SynthViewModel owner, int index, byte left, byte right)
        : base(owner, index, left, right)
    {
    }

    public IReadOnlyList<string> ModeLabels =>
    [
        Loc.Instance["SynthPtModeSet"],
        Loc.Instance["SynthPtModeSweep"],
    ];

    internal void RefreshLocale()
    {
        OnPropertyChanged(nameof(ModeLabels));
        OnPropertyChanged(nameof(ModeIndex));
    }

    protected override int OwnerRowCount => Owner.PtSteps.Count;
    protected override string TableCoalescePrefix => "pt";

    public int ModeIndex
    {
        get => (Left & 0x80) != 0 ? 0 : 1;
        set
        {
            if (value < 0 || value > 1 || value == ModeIndex) return;
            byte next = value == 0
                ? (byte)(0x80 | (Left & 0x0F))
                : (byte)Math.Clamp(Left & 0x7F, 1, 127);
            UpdateByteFromSelector(isByte1: true, next, nameof(ModeIndex));
        }
    }

    public override string DecodedSummary
    {
        get
        {
            if ((Left & 0x80) != 0)
            {
                int pw = ((Left & 0x0F) << 8) | Right;
                return $"Set PW ${pw:X3}";
            }
            if (Left == 0)
                return $"Hold ($00:{Right:X2})";
            sbyte delta = unchecked((sbyte)Right);
            return $"{Left}t, Δ{(delta >= 0 ? "+" : "")}{delta}/t";
        }
    }

    protected override void OnBytesCommitted(bool byte1Changed, bool byte2Changed)
    {
        base.OnBytesCommitted(byte1Changed, byte2Changed);
        if (byte1Changed) OnPropertyChanged(nameof(ModeIndex));
    }

    protected override void CommitOwnerTable(string? coalesceKey) => Owner.CommitPtSteps(coalesceKey);
}

/// <summary>One row of the GoatTracker 2 Filter Table (FTBL) editor.</summary>
public sealed class FtStepVm : ModTableRowVmBase
{
    public FtStepVm(SynthViewModel owner, int index, byte left, byte right)
        : base(owner, index, left, right)
    {
    }

    public IReadOnlyList<string> TypeLabels =>
    [
        Loc.Instance["SynthFtTypeMode"],
        Loc.Instance["SynthFtTypeCutoff"],
        Loc.Instance["SynthFtTypeSweep"],
    ];

    internal void RefreshLocale()
    {
        OnPropertyChanged(nameof(TypeLabels));
        OnPropertyChanged(nameof(TypeIndex));
    }

    protected override int OwnerRowCount => Owner.FtSteps.Count;
    protected override string TableCoalescePrefix => "ft";

    public int TypeIndex
    {
        get => Left >= 0x80 ? 0 : (Left == 0x00 ? 1 : 2);
        set
        {
            if (value < 0 || value > 2 || value == TypeIndex) return;
            byte next = value switch
            {
                0 => (byte)0x90,
                1 => (byte)0x00,
                _ => (byte)0x10,
            };
            UpdateByteFromSelector(isByte1: true, next, nameof(TypeIndex));
        }
    }

    public override string DecodedSummary
    {
        get
        {
            if (Left >= 0x80)
            {
                var modes = new List<string>(3);
                if ((Left & 0x10) != 0) modes.Add("LP");
                if ((Left & 0x20) != 0) modes.Add("BP");
                if ((Left & 0x40) != 0) modes.Add("HP");
                string modeStr = modes.Count > 0 ? string.Join("+", modes) : "Bypass";

                int res = (Right >> 4) & 0x0F;
                var voices = new List<string>(4);
                if ((Right & 0x01) != 0) voices.Add("V1");
                if ((Right & 0x02) != 0) voices.Add("V2");
                if ((Right & 0x04) != 0) voices.Add("V3");
                if ((Right & 0x08) != 0) voices.Add("Ext");
                string maskStr = voices.Count > 0 ? string.Join("+", voices) : "None";
                return $"{modeStr} Res={res} {maskStr}";
            }
            if (Left == 0x00)
                return $"Cut=${Right:X2}";
            sbyte delta = unchecked((sbyte)Right);
            return $"{Left}t, Δ{(delta >= 0 ? "+" : "")}{delta}";
        }
    }

    protected override void OnBytesCommitted(bool byte1Changed, bool byte2Changed)
    {
        base.OnBytesCommitted(byte1Changed, byte2Changed);
        if (byte1Changed) OnPropertyChanged(nameof(TypeIndex));
    }

    protected override void CommitOwnerTable(string? coalesceKey) => Owner.CommitFtSteps(coalesceKey);
}

/// <summary>One 1-based entry of the song-wide GoatTracker 2 Speed Table (STBL).</summary>
public sealed partial class StRowVm : ModTableRowVmBase
{
    public StRowVm(SynthViewModel owner, int ptr, byte left, byte right, bool isBound)
        : base(owner, ptr - 1, left, right)
    {
        _isBoundToCurrent = isBound;
    }

    public int Ptr => Index + 1;
    public string PtrText => $"${Ptr:X2}";
    [ObservableProperty] private bool _isBoundToCurrent;

    protected override int OwnerRowCount => Owner.StRows.Count;
    protected override string TableCoalescePrefix => "st";

    public override string DecodedSummary
    {
        get
        {
            if ((Left & 0x80) != 0)
            {
                int cmp = Left & 0x7E;
                int sh = Math.Clamp(Right & 0x07, 2, 7);
                return $"Calc Vib cmp={cmp} sh={sh}";
            }
            if (Left >= 2 && Right >= 2 && Left <= 0x1F && Right <= 0x1F)
                return $"Swing {Left}/{Right} (${(Left << 8) | Right:X4})";
            return $"16-bit ${(Left << 8) | Right:X4}";
        }
    }

    protected override void CommitOwnerTable(string? coalesceKey) => Owner.CommitStRows(coalesceKey);
}

/// <summary>One suggested song-local combo instrument surfaced by the Mix &amp; Filter Optimizer.</summary>
public sealed partial class ComboSuggestionRowVm : ObservableObject
{
    public ComboSuggestionRowVm(ComboInstrumentSuggestion model, string savingsBadge, string localizedReason)
    {
        _model = model;
        _savingsBadge = savingsBadge;
        _localizedReason = localizedReason;
        _isApplied = model.IsApplied;
        _builtInstrumentId = model.BuiltInstrumentId;
    }

    [ObservableProperty] private ComboInstrumentSuggestion _model;
    [ObservableProperty] private string _savingsBadge;
    [ObservableProperty] private string _localizedReason;
    [ObservableProperty] private bool _isApplied;
    [ObservableProperty] private int? _builtInstrumentId;

    public string SuggestionId => Model.SuggestionId;
    public string Label => Model.Label;
    public string Reason => LocalizedReason;
    public bool CanBuild => !IsApplied;
    public bool CanExportToSidFont => IsApplied && BuiltInstrumentId.HasValue;
    public string BuiltInstrumentBadge => BuiltInstrumentId is { } id ? $"#{id:D2}" : "";

    partial void OnModelChanged(ComboInstrumentSuggestion value)
    {
        OnPropertyChanged(nameof(SuggestionId));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Reason));
    }

    partial void OnLocalizedReasonChanged(string value)
    {
        OnPropertyChanged(nameof(Reason));
    }

    partial void OnIsAppliedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanBuild));
        OnPropertyChanged(nameof(CanExportToSidFont));
    }

    partial void OnBuiltInstrumentIdChanged(int? value)
    {
        OnPropertyChanged(nameof(CanExportToSidFont));
        OnPropertyChanged(nameof(BuiltInstrumentBadge));
    }
}

/// <summary>
/// View model of the "Synth" workspace: SID instrument browser, ADSR / filter / pulse / vibrato rack,
/// wavetable sequencer, GT2 expert registers, SF2 layer builder and keyboard audition.
/// All edits are written straight into the live instrument definitions held by <see cref="PreviewAudioService"/>.
/// </summary>
public sealed partial class SynthViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;
    private readonly AppProgressService _progress;
    private bool _loading;
    private bool _committingTables;
    private bool _suppressSelectionClear;
    private bool _restoringUndo;
    private bool _suppressUndoPush;
    private CancellationTokenSource? _liveSpecCts;
    private CancellationTokenSource? _mixOptCts;

    private sealed record SynthUndoState(
        ProjectInstrumentsData Instruments,
        List<StrophePlanEntry> StrophePlan,
        bool ArrangementEdited,
        List<TrackerCellOverride> Overrides,
        MutableArrangementData? ActiveArrangement,
        int? SelectedId,
        ProjectMixOptimizationLayer? MixOptimization);

    private static ProjectMixOptimizationLayer? CloneMixOptimizationLayer(ProjectMixOptimizationLayer? layer)
    {
        if (layer is null) return null;
        return layer.Report?.ComboSuggestions is { } suggs
            ? layer with { Report = layer.Report with { ComboSuggestions = suggs.ToList() } }
            : layer;
    }

    private MutableArrangementData? GetActiveArrangement() =>
        _session.IsStandaloneMode ? _session.StandaloneSong?.Arrangement : _session.MutableArrangement;

    private static bool ArrangementsEqual(MutableArrangementData? a, MutableArrangementData? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a.Patterns.Count != b.Patterns.Count || a.ChannelOrders.Count != b.ChannelOrders.Count)
            return false;
        for (int i = 0; i < a.Patterns.Count; i++)
        {
            if (a.Patterns[i].RowCount != b.Patterns[i].RowCount
                || !a.Patterns[i].RowBytes.AsSpan().SequenceEqual(b.Patterns[i].RowBytes))
            {
                return false;
            }
        }
        for (int ch = 0; ch < a.ChannelOrders.Count; ch++)
        {
            var oa = a.ChannelOrders[ch];
            var ob = b.ChannelOrders[ch];
            if (oa.LoopOrderIndex != ob.LoopOrderIndex || oa.Slots.Count != ob.Slots.Count)
                return false;
            for (int s = 0; s < oa.Slots.Count; s++)
            {
                if (oa.Slots[s].PatternId != ob.Slots[s].PatternId
                    || oa.Slots[s].RepeatCount != ob.Slots[s].RepeatCount
                    || oa.Slots[s].Transpose != ob.Slots[s].Transpose)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private void SyncTrackerSnapshotFromArrangement(PreviewTrackerSnapshot prevSnap, MutableArrangementData arr)
    {
        int voices = Math.Max(1, prevSnap.NumSids) * 3;
        var chRows = arr.ExpandToChannelRows(voices, out int totalRows);
        if (!_session.BypassTrackerEdits && _session.TrackerOverrides.Count > 0)
            TrackerCellOverride.ApplyTo(chRows, _session.TrackerOverrides);
        var insts = PreviewAudioService.LastSidInstruments.Count > 0
            ? PreviewAudioService.LastSidInstruments.Select(i => i.Clone()).ToList()
            : prevSnap.Instruments.Select(i => i.Clone()).ToList();
        var updatedSnap = PreviewTrackerSnapshot.BuildFromArrangement(
            arr,
            chRows,
            totalRows,
            prevSnap.SecPerRow,
            prevSnap.BarRows,
            prevSnap.BeatRows,
            prevSnap.StropheStrideRows,
            prevSnap.StropheCount,
            prevSnap.TsNum,
            prevSnap.TsDen,
            prevSnap.NumSids,
            prevSnap.ChipModels,
            insts,
            prevSnap.Tables,
            prevSnap.RowTimesSec);
        PreviewAudioService.SetTrackerSnapshot(updatedSnap);
    }

    private SynthUndoState CaptureSynthUndoState() => new(
        Instruments: PreviewAudioService.ExportProjectInstruments(),
        StrophePlan: ProjectSession.CloneStrophePlan(_session.StrophePlan),
        ArrangementEdited: _session.IsArrangementEdited,
        Overrides: _session.TrackerOverrides.Select(o => o.Clone()).ToList(),
        ActiveArrangement: GetActiveArrangement()?.Clone(),
        SelectedId: Selected?.Id,
        MixOptimization: CloneMixOptimizationLayer(PreviewAudioService.GetActiveMixOptimizationLayer()));

    private void RestoreSynthUndoState(SynthUndoState state)
    {
        _restoringUndo = true;
        try
        {
            PreviewAudioService.RestoreProjectInstruments(state.Instruments);
            PreviewAudioService.SetActiveMixOptimizationLayer(CloneMixOptimizationLayer(state.MixOptimization));

            if (!ProjectSession.StrophePlansEqual(_session.StrophePlan, state.StrophePlan)
                || _session.IsArrangementEdited != state.ArrangementEdited)
            {
                _session.RestoreStrophePlan(state.StrophePlan, state.ArrangementEdited);
            }
            bool overridesChanged = !TrackerOverridesEqual(_session.TrackerOverrides, state.Overrides);
            if (overridesChanged)
            {
                _session.RestoreTrackerOverridesOnly(state.Overrides);
            }
            if (!ArrangementsEqual(GetActiveArrangement(), state.ActiveArrangement))
            {
                var restoredArr = state.ActiveArrangement?.Clone();
                if (_session.IsStandaloneMode && _session.StandaloneSong is not null)
                    _session.StandaloneSong.Arrangement = restoredArr;
                else if (!_session.IsStandaloneMode)
                    _session.MutableArrangement = restoredArr;
                _session.SaveCurrentToActiveSubtune();
                if (restoredArr is { Patterns.Count: > 0 } && PreviewAudioService.LastTrackerSnapshot is { } prevSnap)
                    SyncTrackerSnapshotFromArrangement(prevSnap, restoredArr);
                else if (restoredArr is null && _session.HasMidi && !_session.IsStandaloneMode && !_preview.IsPlaying)
                    PreviewAudioService.PrewarmSidSnapshot(_session.BuildPreviewOptions(includePlan: true));
                _session.NotifyTrackerOverridesChanged();
            }
            else if (overridesChanged && GetActiveArrangement() is { Patterns.Count: > 0 } curArr && PreviewAudioService.LastTrackerSnapshot is { } prevSnap2)
            {
                SyncTrackerSnapshotFromArrangement(prevSnap2, curArr);
            }

            RefreshInstruments();
            RebuildStRows();
            if (state.SelectedId is { } sid)
                Select(sid);
            _preview.NotifySidInstrumentsRefreshed();
            _session.MarkDirty();
        }
        finally
        {
            _restoringUndo = false;
        }
    }

    private void PushSynthUndo(string label, SynthUndoState before, SynthUndoState after)
    {
        if (_suppressUndoPush || _restoringUndo || _session.UndoHistory.IsRestoring)
            return;
        _session.UndoHistory.Push(new DelegateUndoCommand(
            label,
            undo: () => RestoreSynthUndoState(before),
            redo: () => RestoreSynthUndoState(after)));
    }

    private void PushSynthCoalesced(string propKey, string label, SynthUndoState before, SynthUndoState after)
    {
        if (_suppressUndoPush || _restoringUndo || _session.UndoHistory.IsRestoring || Current is null)
            return;
        _session.UndoHistory.PushCoalesced(
            $"synth:{Current.Id}:{propKey}",
            label,
            undo: () => RestoreSynthUndoState(before),
            redo: () => RestoreSynthUndoState(after));
    }

    private void PushTableUndo(string? coalesceKey, string label, SynthUndoState before, SynthUndoState after)
    {
        if (coalesceKey is not null && Current is not null)
            PushSynthCoalesced(coalesceKey, label, before, after);
        else
            PushSynthUndo(label, before, after);
    }

    private static bool TrackerOverridesEqual(IReadOnlyList<TrackerCellOverride> a, IReadOnlyList<TrackerCellOverride> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var oa = a[i];
            var ob = b[i];
            if (oa.Channel != ob.Channel
                || oa.Row != ob.Row
                || oa.Note != ob.Note
                || oa.Inst != ob.Inst
                || oa.Cmd != ob.Cmd
                || oa.Data != ob.Data)
            {
                return false;
            }
        }
        return true;
    }

    private static bool RowsEqual(IReadOnlyList<SidFontWtRow>? a, IReadOnlyList<SidFontWtRow>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private readonly MidiInputService _midiIn;
    private readonly bool _ownsMidiIn;
    private readonly HashSet<int> _heldAuditionNotes = [];
    private readonly HashSet<int> _heldMidiNotes = [];
    private bool _disposed;

    public SynthViewModel(
        ProjectSession session,
        PreviewController preview,
        AppProgressService? progress = null,
        MidiInputService? midiInput = null)
    {
        _session = session;
        _preview = preview;
        _progress = progress ?? new AppProgressService();
        _ownsMidiIn = midiInput is null;
        _midiIn = midiInput ?? new MidiInputService();
        _session.MidiLoaded += RefreshInstruments;
        _session.TracksChanged += RefreshInstruments;
        _session.PropertyChanged += OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged += OnLocPropertyChanged;
        PreviewAudioService.InstrumentsCustomized += OnPreviewInstrumentsCustomized;
        _midiIn.NoteOn += OnMidiNoteOn;
        _midiIn.NoteOff += OnMidiNoteOff;
        _midiIn.SelectedDeviceIndexChanged += OnMidiSelectedDeviceIndexChanged;
        _midiIn.DevicesRefreshed += OnMidiDevicesRefreshed;
        Sf2Programs = [.. Catalog.GmNames];
        Sf2ProgramsOptional = [Loc.Instance["SynthSf2None"], .. Catalog.GmNames];
        if (_ownsMidiIn)
            _midiIn.RefreshDevices();
        RefreshInstruments();
    }

    public void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        _session.MidiLoaded -= RefreshInstruments;
        _session.TracksChanged -= RefreshInstruments;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLocPropertyChanged;
        PreviewAudioService.InstrumentsCustomized -= OnPreviewInstrumentsCustomized;
        _midiIn.NoteOn -= OnMidiNoteOn;
        _midiIn.NoteOff -= OnMidiNoteOff;
        _midiIn.SelectedDeviceIndexChanged -= OnMidiSelectedDeviceIndexChanged;
        _midiIn.DevicesRefreshed -= OnMidiDevicesRefreshed;
        ReleaseAllAuditionNotes();
        if (_ownsMidiIn)
            _midiIn.Dispose();
        _liveSpecCts?.Cancel();
        _liveSpecCts?.Dispose();
        _liveSpecCts = null;
        _mixOptCts?.Cancel();
        _mixOptCts?.Dispose();
        _mixOptCts = null;
    }

    private void OnLocPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]")) return;
        if (_ownsMidiIn)
            _midiIn.RefreshDevices();
        int savedEffort = _mixOptEffortIndex;
        int savedReg = _ruleRegisterIndex;
        int savedVel = _ruleVelocityIndex;
        int savedDur = _ruleDurationIndex;
        int savedArt = _ruleArticulationIndex;
        int savedSf2P2 = Sf2Prog2;
        int savedSf2P3 = Sf2Prog3;

        if (Sf2ProgramsOptional.Count > 0)
            Sf2ProgramsOptional[0] = Loc.Instance["SynthSf2None"];
        Sf2Prog2 = savedSf2P2;
        Sf2Prog3 = savedSf2P3;
        OnPropertyChanged(nameof(Sf2Prog2));
        OnPropertyChanged(nameof(Sf2Prog3));

        foreach (var pt in PtSteps) pt.RefreshLocale();
        foreach (var ft in FtSteps) ft.RefreshLocale();

        OnPropertyChanged(nameof(MixOptEffortOptions));
        OnPropertyChanged(nameof(RuleRegisterOptions));
        OnPropertyChanged(nameof(RuleVelocityOptions));
        OnPropertyChanged(nameof(RuleDurationOptions));
        OnPropertyChanged(nameof(RuleArticulationOptions));

        _mixOptEffortIndex = savedEffort;
        _ruleRegisterIndex = savedReg;
        _ruleVelocityIndex = savedVel;
        _ruleDurationIndex = savedDur;
        _ruleArticulationIndex = savedArt;

        OnPropertyChanged(nameof(MixOptEffortIndex));
        OnPropertyChanged(nameof(RuleRegisterIndex));
        OnPropertyChanged(nameof(RuleVelocityIndex));
        OnPropertyChanged(nameof(RuleDurationIndex));
        OnPropertyChanged(nameof(RuleArticulationIndex));

        RefreshMixOptimizationState();
        OnPropertyChanged(nameof(MixComboSuggestionsLabel));
        if (Current is { } cur)
            LoadEditor(cur);
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.HasMidi))
        {
            OnPropertyChanged(nameof(CanOptimizeMix));
            OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
            OnPropertyChanged(nameof(CanAutotuneAll));
            OnPropertyChanged(nameof(CanResetAuto));
            OnPropertyChanged(nameof(ShowVariantRouting));
            OnPropertyChanged(nameof(ShowSf2SpectrogramHint));
        }
        if (e.PropertyName is nameof(ProjectSession.SoundFontPath) or nameof(ProjectSession.HasSoundFont))
        {
            OnPropertyChanged(nameof(ShowSf2SpectrogramHint));
            if (IsSpectrogramMode && HasSelection)
                _ = RefreshLiveSpectrogramAsync();
        }
    }

    private void OnPreviewInstrumentsCustomized()
    {
        bool shouldMarkDirty = _session.HasActiveSong && !_session.IsLoadingProject;
        void Apply()
        {
            if (shouldMarkDirty)
                _session.MarkDirty();
            if (_restoringUndo)
                return;
            var svcList = PreviewAudioService.LastSidInstruments;
            bool listChanged = svcList.Count != Instruments.Count
                || svcList.Any(ins => !Instruments.Any(item => ReferenceEquals(item.Def, ins)));
            if (listChanged)
            {
                RefreshInstruments();
            }
            else
            {
                OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
                OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
                OnPropertyChanged(nameof(CanExportSelectedToIns));
                RefreshMixOptimizationState();
                if (!_committingTables)
                    RebuildStRows();
            }
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>Raised after the instrument list changed (names, new instruments) so dependent views can refresh.</summary>
    public event Action? InstrumentsChanged;

    public ObservableCollection<InstrumentItem> Instruments { get; } = [];
    public ObservableCollection<InstrumentItem> FilteredInstruments { get; } = [];
    public ObservableCollection<WtStepVm> WtSteps { get; } = [];
    public ObservableCollection<PtStepVm> PtSteps { get; } = [];
    public ObservableCollection<FtStepVm> FtSteps { get; } = [];
    public ObservableCollection<StRowVm> StRows { get; } = [];
    public List<string> Sf2Programs { get; }
    public ObservableCollection<string> Sf2ProgramsOptional { get; }

    [ObservableProperty] private string _searchText = "";
    private InstrumentItem? _selected;
    public InstrumentItem? Selected
    {
        get => _selected;
        set
        {
            if (_suppressSelectionClear && value is null)
                return;
            int? prevId = _selected?.Id;
            if (SetProperty(ref _selected, value))
            {
                if (prevId is not null && prevId != value?.Id)
                    ReleaseAllAuditionNotes();
                OnSelectedChanged(value);
            }
        }
    }
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private string _idText = "";
    [ObservableProperty] private string _instName = "";
    [ObservableProperty] private string _registerHex = "";
    [ObservableProperty] private int _attack;
    [ObservableProperty] private int _decay;
    [ObservableProperty] private int _sustain;
    [ObservableProperty] private int _release;
    [ObservableProperty] private bool _filterEnabled;
    [ObservableProperty] private bool _filterLp = true;
    [ObservableProperty] private bool _filterBp;
    [ObservableProperty] private bool _filterHp;
    [ObservableProperty] private bool _filterV1 = true;
    [ObservableProperty] private bool _filterV2 = true;
    [ObservableProperty] private bool _filterV3 = true;
    [ObservableProperty] private bool _filterExt;
    [ObservableProperty] private double _cutoff = 128;
    [ObservableProperty] private double _resonance;
    [ObservableProperty] private double _pulseWidth = 2048;
    [ObservableProperty] private double _pulseLfo;
    [ObservableProperty] private bool _vibratoEnabled;
    [ObservableProperty] private double _vibratoDelay = 18;
    [ObservableProperty] private double _vibratoDepth = 3;
    [ObservableProperty] private double _vibratoSpeed = 4;
    [ObservableProperty] private string _firstWaveText = "0x09";
    [ObservableProperty] private string _gateTimerText = "0x02";
    [ObservableProperty] private string _vibDelayText = "0x00";
    [ObservableProperty] private bool _hardRestartEnabled = true;
    [ObservableProperty] private bool _gateOffEnabled = true;
    [ObservableProperty] private int _hardRestartTicks = 2;
    [ObservableProperty] private bool _firstWaveTestGate = true;
    [ObservableProperty] private bool _firstWaveLegatoNoReset;
    private byte _lastActiveFirstWave = 0x09;

    public decimal? HardRestartTicksDec
    {
        get => HardRestartTicks;
        set { if (value is { } v) HardRestartTicks = Math.Clamp((int)decimal.Round(v), 0, 63); }
    }
    [ObservableProperty] private string _pointersText = "";
    [ObservableProperty] private List<string> _loopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _loopIndex;
    [ObservableProperty] private int _tableEditorTabIndex;
    [ObservableProperty] private List<string> _ptLoopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _ptLoopIndex;
    [ObservableProperty] private List<string> _ftLoopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _ftLoopIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private int _sf2Prog1 = 73;
    [ObservableProperty] private int _sf2Prog2;
    [ObservableProperty] private int _sf2Prog3;
    [ObservableProperty] private bool _isBuildingSf2;
    [ObservableProperty] private int _workspaceModeIndex;
    [ObservableProperty] private SidFontVisualRecord? _liveSpecVisual;
    [ObservableProperty] private SidFontVisualRecord? _liveRefVisual;
    [ObservableProperty] private bool _isRenderingVisuals;
    [ObservableProperty] private bool _proRoutingMode;
    [ObservableProperty] private bool _hasVariantRouting;
    partial void OnHasVariantRoutingChanged(bool value) => OnPropertyChanged(nameof(ShowVariantRouting));
    public bool ShowVariantRouting => _session.HasMidi || HasVariantRouting;
    public bool ShowSf2SpectrogramHint => _session.HasMidi && !_session.HasSoundFont;
    [ObservableProperty] private bool _preferTrackOverrides = true;
    [ObservableProperty] private bool _useLoadedInstrumentsOnly;
    public bool CanUseLoadedInstrumentsOnly => CanOptimizeMix && HasInstruments;
    public bool HasManualArrangementOrInstrumentEdits => _session.IsArrangementEdited || PreviewAudioService.IsManualInstrumentMode;
    private int _ruleRegisterIndex;
    public int RuleRegisterIndex
    {
        get => _ruleRegisterIndex;
        set { if (value >= 0 && SetProperty(ref _ruleRegisterIndex, value)) OnRuleRegisterIndexChanged(value); }
    }
    private int _ruleVelocityIndex;
    public int RuleVelocityIndex
    {
        get => _ruleVelocityIndex;
        set { if (value >= 0 && SetProperty(ref _ruleVelocityIndex, value)) OnRuleVelocityIndexChanged(value); }
    }
    private int _ruleDurationIndex;
    public int RuleDurationIndex
    {
        get => _ruleDurationIndex;
        set { if (value >= 0 && SetProperty(ref _ruleDurationIndex, value)) OnRuleDurationIndexChanged(value); }
    }
    private int _ruleArticulationIndex;
    public int RuleArticulationIndex
    {
        get => _ruleArticulationIndex;
        set { if (value >= 0 && SetProperty(ref _ruleArticulationIndex, value)) OnRuleArticulationIndexChanged(value); }
    }

    [ObservableProperty] private int _ruleMinPitch;
    [ObservableProperty] private int _ruleMaxPitch = 127;
    [ObservableProperty] private int _ruleMinVel = 1;
    [ObservableProperty] private int _ruleMaxVel = 127;
    [ObservableProperty] private double _ruleMinDurSec;
    [ObservableProperty] private double _ruleMaxDurSec = 99.0;
    [ObservableProperty] private int _auditionVelocity = 96;

    public decimal? RuleMinPitchDec { get => RuleMinPitch; set { if (value is { } v) RuleMinPitch = Math.Clamp((int)decimal.Round(v), 0, 127); } }
    public decimal? RuleMaxPitchDec { get => RuleMaxPitch; set { if (value is { } v) RuleMaxPitch = Math.Clamp((int)decimal.Round(v), 0, 127); } }
    public decimal? RuleMinVelDec { get => RuleMinVel; set { if (value is { } v) RuleMinVel = Math.Clamp((int)decimal.Round(v), 1, 127); } }
    public decimal? RuleMaxVelDec { get => RuleMaxVel; set { if (value is { } v) RuleMaxVel = Math.Clamp((int)decimal.Round(v), 1, 127); } }
    public decimal? RuleMinDurSecDec { get => (decimal)Math.Round(RuleMinDurSec, 2); set { if (value is { } v) RuleMinDurSec = Math.Clamp((double)v, 0.0, 99.0); } }
    public decimal? RuleMaxDurSecDec { get => (decimal)Math.Round(RuleMaxDurSec, 2); set { if (value is { } v) RuleMaxDurSec = Math.Clamp((double)v, 0.0, 99.0); } }
    public decimal? AuditionVelocityDec { get => AuditionVelocity; set { if (value is { } v) AuditionVelocity = Math.Clamp((int)decimal.Round(v), 1, 127); } }
    [ObservableProperty] private bool _auditionSelectedLayerOnly;
    [ObservableProperty] private bool _isMixOptimizing;
    private int _mixOptEffortIndex;
    public int MixOptEffortIndex
    {
        get => _mixOptEffortIndex;
        set
        {
            if (value < 0) return;
            SetProperty(ref _mixOptEffortIndex, Math.Clamp(value, 0, 2));
        }
    }

    public IReadOnlyList<string> MixOptEffortOptions =>
    [
        Loc.Instance["MixOptEffortFast"],
        Loc.Instance["MixOptEffortStandard"],
        Loc.Instance["MixOptEffortThorough"],
    ];

    private MixOptimizationEffort SelectedMixEffort => MixOptEffortIndex switch
    {
        1 => MixOptimizationEffort.Standard,
        2 => MixOptimizationEffort.Thorough,
        _ => MixOptimizationEffort.Fast,
    };
    [ObservableProperty] private bool _hasMixOptimizationOverlay;
    [ObservableProperty] private bool _isMixReportExpanded = true;
    [ObservableProperty] private string _mixReportHeaderText = "";
    [ObservableProperty] private string _mixReportMetricsText = "";
    [ObservableProperty] private string _mixStatFiltersValue = "0";
    [ObservableProperty] private string _mixStatVolValue = "0";
    [ObservableProperty] private string _mixStatTiersValue = "0";
    [ObservableProperty] private string _mixStatSubVarsValue = "0";
    [ObservableProperty] private string _mixStatLossValue = FormatLossRange(0.0, 0.0);
    [ObservableProperty] private bool _isMixLossImproved;
    [ObservableProperty] private string? _mixReportNoSf2Warning;

    public ObservableCollection<ComboSuggestionRowVm> ComboSuggestions { get; } = [];
    public bool HasComboSuggestions => ComboSuggestions.Count > 0;
    public bool CanExportSelectedToCustomSidFont => Current is not null && !IsBusy && !IsMixOptimizing;
    public bool CanExportSelectedToIns => Current is not null && !IsBusy && !IsMixOptimizing;
    public bool CanImportIns => !IsBusy && !IsMixOptimizing;
    public bool CanExportBank => HasInstruments && !IsBusy && !IsMixOptimizing;
    public bool CanOptimizeMix => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanAutotuneAll => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanResetMixOpt => HasMixOptimizationOverlay && !IsBusy && !IsMixOptimizing;
    public bool CanResetAuto => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanRunMixAction => !IsBusy && !IsMixOptimizing;
    public bool CanBuildSf2 => !IsBuildingSf2 && !IsMixOptimizing;
    public bool HasMixReportNoSf2Warning => !string.IsNullOrWhiteSpace(MixReportNoSf2Warning);
    public bool ShowComboSuggestionsPanel => HasMixOptimizationOverlay && HasComboSuggestions && IsMixReportExpanded;
    public string MixComboSuggestionsLabel => Loc.Format("MixOptComboSuggestionsChip", ComboSuggestions.Count);

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOptimizeMix));
        OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
        OnPropertyChanged(nameof(CanAutotuneAll));
        OnPropertyChanged(nameof(CanResetMixOpt));
        OnPropertyChanged(nameof(CanResetAuto));
        OnPropertyChanged(nameof(CanRunMixAction));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanDuplicateSelected));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        OnPropertyChanged(nameof(CanImportIns));
        OnPropertyChanged(nameof(CanExportBank));
    }

    partial void OnIsMixOptimizingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOptimizeMix));
        OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
        OnPropertyChanged(nameof(CanAutotuneAll));
        OnPropertyChanged(nameof(CanResetMixOpt));
        OnPropertyChanged(nameof(CanResetAuto));
        OnPropertyChanged(nameof(CanRunMixAction));
        OnPropertyChanged(nameof(CanBuildSf2));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanDuplicateSelected));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        OnPropertyChanged(nameof(CanImportIns));
        OnPropertyChanged(nameof(CanExportBank));
    }

    partial void OnIsBuildingSf2Changed(bool value)
    {
        OnPropertyChanged(nameof(CanBuildSf2));
    }

    partial void OnHasMixOptimizationOverlayChanged(bool value)
    {
        OnPropertyChanged(nameof(CanResetMixOpt));
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
    }

    partial void OnIsMixReportExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
    }

    partial void OnMixReportNoSf2WarningChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMixReportNoSf2Warning));
    }

    private bool _loadingRule;

    public IReadOnlyList<string> RuleRegisterOptions => [Loc.Instance["SynthRuleAllRange0_127"], "Low (0–54)", "Mid (55–72)", "High (73–127)", Loc.Instance["PresetCustom"]];
    public IReadOnlyList<string> RuleVelocityOptions => [Loc.Instance["SynthRuleAllRange1_127"], "Soft (1–63)", "Mid (64–99)", "Hard (100–127)", Loc.Instance["PresetCustom"]];
    public IReadOnlyList<string> RuleDurationOptions
    {
        get
        {
            var c = Loc.Instance.CurrentCulture;
            return
            [
                Loc.Instance["SynthRuleAll"],
                Loc.Format("SynthRuleDurShort", 0.35.ToString("0.##", c)),
                Loc.Format("SynthRuleDurLong", 0.35.ToString("0.##", c), 1.5.ToString("0.#", c)),
                Loc.Format("SynthRuleDurSustained", 1.5.ToString("0.#", c)),
                Loc.Instance["PresetCustom"],
            ];
        }
    }
    public IReadOnlyList<string> RuleArticulationOptions => [Loc.Instance["SynthRuleAll"], "Retrigger", "Legato"];

    public bool IsRackMode { get => WorkspaceModeIndex == 0; set { if (value) WorkspaceModeIndex = 0; } }
    public bool IsSpectrogramMode { get => WorkspaceModeIndex == 1; set { if (value) WorkspaceModeIndex = 1; } }
    public bool IsSidFontImportMode { get => WorkspaceModeIndex == 2; set { if (value) WorkspaceModeIndex = 2; } }
    public bool ShowRightWorkspace => HasSelection || IsSidFontImportMode;
    public bool IsComboInstrument => ResolveComboRoot(Current) is not null;
    public bool IsSelectedModifiedFromBaseline => Current is { } c && PreviewAudioService.IsInstrumentModifiedFromBaseline(c.Id);
    public bool ShowEmptyState => IsRackMode && !HasSelection;
    public string ReplaceSlotLabel => Selected is { } s
        ? Loc.Format("SynthReplaceSlot", $"#{s.Id:D2}")
        : Loc.Instance["SynthReplaceNoSelection"];
    public string AddVariantLabel => Selected is { } s
        ? Loc.Format("SynthAddVariant", $"#{s.Id:D2}")
        : "";

    public ObservableCollection<string> MidiInDevices => _midiIn.DeviceNames;
    private int? _pendingRevertedMidiIndex;
    private int _suppressMidiSelectionDepth;

    /// <summary>Temporarily suppresses TwoWay ComboBox selection writebacks while re-syncing the control.</summary>
    internal IDisposable SuppressMidiSelectionScope()
    {
        _suppressMidiSelectionDepth++;
        return new MidiSelectionSuppressScope(this);
    }

    private sealed class MidiSelectionSuppressScope(SynthViewModel owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._suppressMidiSelectionDepth = Math.Max(0, owner._suppressMidiSelectionDepth - 1);
        }
    }

    public int MidiInDeviceIndex
    {
        get => _pendingRevertedMidiIndex ?? _midiIn.SelectedDeviceIndex;
        set
        {
            if (_suppressMidiSelectionDepth > 0 || value < 0)
                return;
            _midiIn.SelectedDeviceIndex = value;
            if (_midiIn.SelectedDeviceIndex != value)
            {
                _pendingRevertedMidiIndex = value;
                OnPropertyChanged(nameof(MidiInDeviceIndex));
                Dispatcher.UIThread.Post(() =>
                {
                    _pendingRevertedMidiIndex = null;
                    if (!_disposed)
                        OnPropertyChanged(nameof(MidiInDeviceIndex));
                }, DispatcherPriority.Normal);
            }
        }
    }
    public bool IsMidiRoutingActive { get; set; } = true;
    public bool HasHeldAuditionNotes => _heldAuditionNotes.Count > 0 || _heldMidiNotes.Count > 0;
    public event Action<int, bool>? MidiHeldNoteChanged;
    public event Action? MidiDevicesRefreshed;

    public void RefreshMidiDevices() => _midiIn.RefreshDevices();

    private void OnMidiDevicesRefreshed() => MidiDevicesRefreshed?.Invoke();

    private void OnMidiSelectedDeviceIndexChanged(int idx)
    {
        OnPropertyChanged(nameof(MidiInDeviceIndex));
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                OnPropertyChanged(nameof(MidiInDeviceIndex));
        }, DispatcherPriority.Normal);
    }

    private void OnMidiNoteOn(int pitch, int velocity) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMidiRoutingActive)
                HandleMidiNoteOn(pitch, velocity);
        });

    private void OnMidiNoteOff(int pitch) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMidiRoutingActive)
                HandleMidiNoteOff(pitch);
        });

    private void PushLiveAuditionParamsIfHeld()
    {
        if (_loading || Current is null || !HasHeldAuditionNotes)
            return;
        PreviewAudioService.UpdateLiveAuditionParams(Current, _session.Multispeed);
    }

    public event Action? VisualsUpdated;

    partial void OnWorkspaceModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsRackMode));
        OnPropertyChanged(nameof(IsSpectrogramMode));
        OnPropertyChanged(nameof(IsSidFontImportMode));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        if (value == 1)
            _ = RefreshLiveSpectrogramAsync();
    }

    public bool HasInstruments => Instruments.Count > 0;
    public bool CanAddStep => WtSteps.Count < 15;
    public bool CanAddPtStep => PtSteps.Count < 15;
    public bool CanAddFtStep => FtSteps.Count < 15;
    public bool CanAddStRow => StRows.Count < Gt2Constants.MaxTableRows;
    public bool IsPtTab => TableEditorTabIndex == 0;
    public bool IsFtTab => TableEditorTabIndex == 1;
    public bool IsStTab => TableEditorTabIndex == 2;
    public InstrumentDef? Current => Selected?.Def;

    partial void OnTableEditorTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsPtTab));
        OnPropertyChanged(nameof(IsFtTab));
        OnPropertyChanged(nameof(IsStTab));
    }

    // ───────────────────────────── Instrument list ─────────────────────────────

    private readonly HashSet<int> _collapsedGroups = [];
    private readonly HashSet<int> _knownGroups = [];

    public void ToggleGroupCollapse(InstrumentItem? item)
    {
        int gid = item?.GroupKey > 0 ? item.GroupKey : (item?.Rule?.GroupId ?? 0);
        if (gid <= 0) return;
        if (!_collapsedGroups.Add(gid))
            _collapsedGroups.Remove(gid);
        RefreshInstruments();
    }

    public void RefreshInstruments()
    {
        var insts = PreviewAudioService.LastSidInstruments;
        var rules = PreviewAudioService.GetAllVariantRules();
        var subLayerToParent = new Dictionary<int, int>();
        foreach (var ins in insts)
        {
            if (ins.DualLayerInstId > 0)
                subLayerToParent.TryAdd(ins.DualLayerInstId, ins.Id);
            if (ins.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in ins.ExtraLayers)
                    if (ex.InstId > 0) subLayerToParent.TryAdd(ex.InstId, ins.Id);
            }
        }
        foreach (var ins in insts)
        {
            if (ins.BakedFromInstId > 0 && subLayerToParent.TryGetValue(ins.BakedFromInstId, out int parentId))
                subLayerToParent.TryAdd(ins.Id, parentId);
        }

        int? prevId = Selected?.Id;
        var prevDefs = new Dictionary<int, InstrumentDef>();
        foreach (var existing in Instruments)
            prevDefs.TryAdd(existing.Id, existing.Def);

        InstrumentDef ReuseIfUnchanged(InstrumentDef def) =>
            prevDefs.TryGetValue(def.Id, out var prev) && IsEquivalentInstrumentSnapshot(prev, def)
                ? prev
                : def;

        _suppressSelectionClear = true;
        try
        {
            Instruments.Clear();

            // Group variants and multi-voice sub-layers next to their primary slot while preserving song order
            var emitted = new HashSet<int>();
            foreach (var rawInst in insts)
            {
                var i = ReuseIfUnchanged(rawInst);
                if (!emitted.Add(i.Id)) continue;
                rules.TryGetValue(i.Id, out var r);
                int ruleGid = r?.GroupId > 0 ? r.GroupId : 0;

                var children = new List<(InstrumentDef Def, InstrumentVariantRule? Rule, bool IsSub)>();
                if (ruleGid > 0)
                {
                    foreach (var m in insts)
                    {
                        if (m.Id == i.Id) continue;
                        if (subLayerToParent.ContainsKey(m.Id)) continue;
                        if (rules.TryGetValue(m.Id, out var mr) && mr.GroupId == ruleGid)
                            children.Add((m, mr, false));
                    }
                }

                // Collect sub-layers belonging to i (and any variant members in i's group)
                var groupMemberIds = new HashSet<int> { i.Id };
                foreach (var c in children) groupMemberIds.Add(c.Def.Id);
                foreach (var m in insts)
                {
                    if (m.Id == i.Id || children.Any(c => c.Def.Id == m.Id)) continue;
                    if (subLayerToParent.TryGetValue(m.Id, out int parentId) && groupMemberIds.Contains(parentId))
                        children.Add((m, null, true));
                }

                int groupKey = ruleGid > 0 ? ruleGid : (children.Count > 0 ? i.Id : 0);
                int totalCount = 1 + children.Count;
                bool isMulti = totalCount > 1;
                if (isMulti && groupKey > 0 && _knownGroups.Add(groupKey))
                    _collapsedGroups.Add(groupKey);
                bool collapsed = isMulti && groupKey > 0 && _collapsedGroups.Contains(groupKey);

                Instruments.Add(new InstrumentItem(
                    i,
                    r,
                    IsGroupChild: isMulti && ruleGid > 0 && i.Id != ruleGid,
                    IsGroupHeader: isMulti && (ruleGid <= 0 || i.Id == ruleGid),
                    GroupVariantCount: totalCount,
                    IsCollapsed: collapsed,
                    GroupKey: groupKey,
                    IsSubLayer: subLayerToParent.ContainsKey(i.Id)));

                foreach (var (m, mr, isSub) in children)
                {
                    if (!emitted.Add(m.Id)) continue;
                    Instruments.Add(new InstrumentItem(
                        ReuseIfUnchanged(m),
                        mr,
                        IsGroupChild: true,
                        IsGroupHeader: false,
                        GroupVariantCount: totalCount,
                        IsCollapsed: collapsed,
                        GroupKey: groupKey,
                        IsSubLayer: isSub));
                }
            }

            ApplyFilterCore();
        }
        finally
        {
            _suppressSelectionClear = false;
        }

        OnPropertyChanged(nameof(HasInstruments));
        OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
        OnPropertyChanged(nameof(IsComboInstrument));
        OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        OnPropertyChanged(nameof(CanExportBank));

        var keep = prevId is { } pid ? FilteredInstruments.FirstOrDefault(i => i.Id == pid) : null;
        if (keep is null && prevId is { } childPid && Instruments.FirstOrDefault(i => i.Id == childPid) is { IsGroupChild: true } prevChild)
        {
            int gk = prevChild.GroupKey > 0 ? prevChild.GroupKey : (prevChild.Rule?.GroupId ?? 0);
            keep = FilteredInstruments.FirstOrDefault(x => x.IsGroupHeader && (x.GroupKey == gk || x.Id == gk));
        }
        keep ??= FilteredInstruments.FirstOrDefault() ?? Instruments.FirstOrDefault();
        Selected = keep;
        RefreshMixOptimizationState();
        InstrumentsChanged?.Invoke();
    }

    private static bool IsEquivalentInstrumentSnapshot(InstrumentDef a, InstrumentDef b) =>
        a.Id == b.Id
        && string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && a.Ad == b.Ad
        && a.Sr == b.Sr
        && a.FirstWave == b.FirstWave
        && a.WtPtr == b.WtPtr
        && a.PtPtr == b.PtPtr
        && a.FtPtr == b.FtPtr
        && a.StPtr == b.StPtr
        && a.VibDelay == b.VibDelay
        && a.GateTimer == b.GateTimer
        && a.DrumLayerInstId == b.DrumLayerInstId
        && a.DualLayerInstId == b.DualLayerInstId
        && a.BakedFromInstId == b.BakedFromInstId
        && a.IsPerNoteFilter == b.IsPerNoteFilter
        && Equals(a.AutoVariantRule, b.AutoVariantRule)
        && AreExtraLayersEqual(a.ExtraLayers, b.ExtraLayers);

    private static bool AreExtraLayersEqual(List<ExtraVoiceLayerSpec>? a, List<ExtraVoiceLayerSpec>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!Equals(a[i], b[i])) return false;
        return true;
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var sel = Selected;
        _suppressSelectionClear = true;
        try
        {
            ApplyFilterCore();
        }
        finally
        {
            _suppressSelectionClear = false;
        }
        if (sel is not null)
        {
            if (FilteredInstruments.Contains(sel))
            {
                if (ReferenceEquals(Selected, sel))
                    OnPropertyChanged(nameof(Selected));
                else
                    Selected = sel;
            }
            else if (string.IsNullOrWhiteSpace(SearchText) && sel.IsGroupChild)
            {
                int gk = sel.GroupKey > 0 ? sel.GroupKey : (sel.Rule?.GroupId ?? 0);
                var header = FilteredInstruments.FirstOrDefault(x => x.IsGroupHeader && (x.GroupKey == gk || x.Id == gk));
                if (header is not null)
                    Selected = header;
            }
        }
    }

    private void ApplyFilterCore()
    {
        FilteredInstruments.Clear();
        string q = SearchText?.Trim() ?? "";
        foreach (var i in Instruments)
        {
            if (q.Length == 0)
            {
                int gk = i.GroupKey > 0 ? i.GroupKey : (i.Rule?.GroupId ?? 0);
                if (i.IsGroupChild && gk > 0 && _collapsedGroups.Contains(gk))
                    continue;
                FilteredInstruments.Add(i);
            }
            else if (i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.IdText.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredInstruments.Add(i);
            }
        }
    }

    public void Select(int? id)
    {
        if (id is { } v && Instruments.FirstOrDefault(i => i.Id == v) is { } item)
        {
            if (!FilteredInstruments.Contains(item)) SearchText = "";
            Selected = item;
        }
    }

    private void OnSelectedChanged(InstrumentItem? value)
    {
        HasSelection = value is not null;
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanDuplicateSelected));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
        OnPropertyChanged(nameof(IsComboInstrument));
        OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        if (value is not null)
        {
            LoadEditor(value.Def);
            LoadVariantRule(value.Def);
            if (IsSpectrogramMode)
                _ = RefreshLiveSpectrogramAsync();
        }
        else
        {
            HasVariantRouting = false;
        }
    }

    private void LoadVariantRule(InstrumentDef ins)
    {
        _loadingRule = true;
        try
        {
            var r = PreviewAudioService.GetVariantRule(ins.Id);
            HasVariantRouting = r is not null;
            r ??= new InstrumentVariantRule { GroupId = ins.Id, GroupName = ins.Name };
            RuleMinPitch = r.MinPitch;
            RuleMaxPitch = r.MaxPitch;
            RuleMinVel = r.MinVelocity;
            RuleMaxVel = r.MaxVelocity;
            RuleMinDurSec = r.MinDurationSec;
            RuleMaxDurSec = r.MaxDurationSec;
            RuleRegisterIndex = r.RegisterPreset switch { "low" => 1, "mid" => 2, "high" => 3, "custom" => 4, _ => 0 };
            RuleVelocityIndex = r.VelocityPreset switch { "soft" => 1, "mid" => 2, "hard" => 3, "custom" => 4, _ => 0 };
            RuleDurationIndex = r.DurationPreset switch { "short" => 1, "long" => 2, "sustained" => 3, "custom" => 4, _ => 0 };
            RuleArticulationIndex = r.Articulation switch { "retrigger" => 1, "legato" => 2, _ => 0 };
        }
        finally
        {
            _loadingRule = false;
        }
    }

    private void OnRuleRegisterIndexChanged(int value)
    {
        if (_loadingRule || value == 4) return;
        string p = value switch { 1 => "low", 2 => "mid", 3 => "high", _ => "any" };
        var (minP, maxP) = InstrumentVariantRule.RegisterBounds(p);
        _loadingRule = true;
        RuleMinPitch = minP;
        RuleMaxPitch = maxP;
        _loadingRule = false;
        CommitVariantRule();
    }

    private void OnRuleVelocityIndexChanged(int value)
    {
        if (_loadingRule || value == 4) return;
        string p = value switch { 1 => "soft", 2 => "mid", 3 => "hard", _ => "any" };
        var (minV, maxV) = InstrumentVariantRule.VelocityBounds(p);
        _loadingRule = true;
        RuleMinVel = minV;
        RuleMaxVel = maxV;
        _loadingRule = false;
        CommitVariantRule();
    }

    private void OnRuleDurationIndexChanged(int value)
    {
        if (_loadingRule || value == 4) return;
        string p = value switch { 1 => "short", 2 => "long", 3 => "sustained", _ => "any" };
        var (minD, maxD) = InstrumentVariantRule.DurationBounds(p);
        _loadingRule = true;
        RuleMinDurSec = Math.Round(minD, 2);
        RuleMaxDurSec = Math.Round(maxD, 2);
        _loadingRule = false;
        CommitVariantRule();
    }

    private void OnRuleArticulationIndexChanged(int value)
    {
        if (!_loadingRule) CommitVariantRule();
    }

    partial void OnRuleMinPitchChanged(int value) { OnPropertyChanged(nameof(RuleMinPitchDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMaxPitchChanged(int value) { OnPropertyChanged(nameof(RuleMaxPitchDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMinVelChanged(int value) { OnPropertyChanged(nameof(RuleMinVelDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMaxVelChanged(int value) { OnPropertyChanged(nameof(RuleMaxVelDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMinDurSecChanged(double value) { OnPropertyChanged(nameof(RuleMinDurSecDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMaxDurSecChanged(double value) { OnPropertyChanged(nameof(RuleMaxDurSecDec)); SyncNumericRuleAndCommit(); }
    partial void OnAuditionVelocityChanged(int value) => OnPropertyChanged(nameof(AuditionVelocityDec));

    private void SyncNumericRuleAndCommit()
    {
        if (_loadingRule || Current is null) return;
        var temp = BuildRuleFromUi(Current);
        _loadingRule = true;
        RuleRegisterIndex = temp.RegisterPreset switch { "low" => 1, "mid" => 2, "high" => 3, "custom" => 4, _ => 0 };
        RuleVelocityIndex = temp.VelocityPreset switch { "soft" => 1, "mid" => 2, "hard" => 3, "custom" => 4, _ => 0 };
        RuleDurationIndex = temp.DurationPreset switch { "short" => 1, "long" => 2, "sustained" => 3, "custom" => 4, _ => 0 };
        _loadingRule = false;
        CommitVariantRule(temp);
    }

    private InstrumentVariantRule BuildRuleFromUi(InstrumentDef ins)
    {
        var existing = PreviewAudioService.GetVariantRule(ins.Id);
        int minP = Math.Clamp(RuleMinPitch, 0, 127);
        int maxP = Math.Clamp(RuleMaxPitch, minP, 127);
        int minV = Math.Clamp(RuleMinVel, 1, 127);
        int maxV = Math.Clamp(RuleMaxVel, minV, 127);
        float minD = (float)Math.Clamp(RuleMinDurSec, 0.0, 99.0);
        float maxD = (float)Math.Clamp(RuleMaxDurSec, minD, 99.0);
        string art = RuleArticulationIndex switch { 1 => "retrigger", 2 => "legato", _ => "any" };
        return new InstrumentVariantRule
        {
            GroupId = existing?.GroupId > 0 ? existing.GroupId : ins.Id,
            GroupName = !string.IsNullOrWhiteSpace(existing?.GroupName) ? existing.GroupName : ins.Name,
            MinPitch = minP,
            MaxPitch = maxP,
            MinVelocity = minV,
            MaxVelocity = maxV,
            MinDurationSec = minD,
            MaxDurationSec = maxD,
            Articulation = art,
        };
    }

    private void CommitVariantRule(InstrumentVariantRule? rule = null)
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        PreviewAudioService.SetVariantRule(Current.Id, rule ?? BuildRuleFromUi(Current));
        HasVariantRouting = true;
        RefreshInstruments();
        PushSynthUndo("Variant Rule", before, CaptureSynthUndoState());
    }

    public void CloneCurrentAsVariant()
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        var cloned = PreviewAudioService.CloneAsVariant(Current.Id);
        if (cloned is null) return;
        RefreshInstruments();
        Select(cloned.Id);
        PushSynthUndo("Clone Variant", before, CaptureSynthUndoState());
    }

    public bool CanDeleteSelected => Selected is not null && !IsBusy && !IsMixOptimizing;
    public bool CanDuplicateSelected => Selected is not null && !IsBusy && !IsMixOptimizing;

    [RelayCommand]
    public void DuplicateSelectedInstrument()
    {
        if (Current is not { } cur || !CanDuplicateSelected)
            return;
        var before = CaptureSynthUndoState();
        int newId = PreviewAudioService.DuplicateInstrument(cur.Id);
        if (newId <= 0)
        {
            _session.NotifyStatus(Loc.Format("SynthDuplicateCapReached", Gt2Constants.MaxInstruments));
            return;
        }
        RefreshInstruments();
        Select(newId);
        WorkspaceModeIndex = 0;
        PushSynthUndo("Duplicate Instrument", before, CaptureSynthUndoState());
    }

    public void DeleteSelectedInstrument()
    {
        if (Selected is not { } item || !CanDeleteSelected)
            return;
        var before = CaptureSynthUndoState();
        int idx = Instruments.IndexOf(item);
        var beforeIds = PreviewAudioService.LastSidInstruments.Select(i => i.Id).ToHashSet();
        bool ok = item.IsGroupHeader && item.Rule is { GroupId: > 0 } r
            ? PreviewAudioService.DeleteInstrumentGroup(r.GroupId)
            : PreviewAudioService.DeleteInstrument(item.Id);
        if (!ok)
            return;

        var afterIds = PreviewAudioService.LastSidInstruments.Select(i => i.Id).ToHashSet();
        beforeIds.ExceptWith(afterIds);
        if (beforeIds.Count > 0)
            CleanupDeletedInstrumentReferences(beforeIds);

        RefreshMixOptimizationState();
        RefreshInstruments();
        if (Instruments.Count > 0)
        {
            int nextIdx = Math.Clamp(idx, 0, Instruments.Count - 1);
            Select(Instruments[nextIdx].Id);
        }
        PushSynthUndo("Delete Instrument", before, CaptureSynthUndoState());
    }

    private void CleanupDeletedInstrumentReferences(HashSet<int> removedIds)
    {
        foreach (var entry in _session.StrophePlan)
        {
            if (entry.LeadSidInstrumentId is { } lid && removedIds.Contains(lid))
                entry.LeadSidInstrumentId = null;

            if (entry.LeadBarOverrides is { Count: > 0 } leadBars)
            {
                foreach (var b in leadBars)
                    if (b.SidInstrumentId is { } bid && removedIds.Contains(bid))
                        b.SidInstrumentId = null;
                leadBars.RemoveAll(b => !b.HasAnyOverride);
                if (leadBars.Count == 0)
                    entry.LeadBarOverrides = null;
            }

            foreach (var slot in entry.AccompanimentSlots)
            {
                if (slot.SidInstrumentId is { } sid && removedIds.Contains(sid))
                    slot.SidInstrumentId = null;

                if (slot.BarOverrides is { Count: > 0 } slotBars)
                {
                    foreach (var b in slotBars)
                        if (b.SidInstrumentId is { } bid && removedIds.Contains(bid))
                            b.SidInstrumentId = null;
                    slotBars.RemoveAll(b => !b.HasAnyOverride);
                    if (slotBars.Count == 0)
                        slot.BarOverrides = null;
                }
            }
        }

        bool trackerChanged = false;
        foreach (var ov in _session.TrackerOverrides)
        {
            if (ov.Inst is { } instId && removedIds.Contains(instId))
            {
                ov.Inst = null;
                trackerChanged = true;
            }
        }
        if (trackerChanged)
        {
            _session.TrackerOverrides.RemoveAll(ov => !ov.HasAnyChange);
            _session.NotifyTrackerOverridesChanged();
        }

        foreach (var row in ComboSuggestions)
        {
            if (row.BuiltInstrumentId is { } bid && removedIds.Contains(bid))
            {
                row.Model = row.Model with { IsApplied = false, BuiltInstrumentId = null };
                row.IsApplied = false;
                row.BuiltInstrumentId = null;
            }
        }
    }

    public async Task ResetAutoInstrumentsAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing) return;
        var before = CaptureSynthUndoState();
        IsBusy = true;
        try
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            await _preview.AutotuneAndRefreshAsync();
            PushSynthUndo("Reset Auto Instruments", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ResetSelectedToBaseline()
    {
        if (Current is not { } cur) return;
        var before = CaptureSynthUndoState();
        if (!PreviewAudioService.ResetInstrumentToBaseline(cur.Id)) return;
        RefreshInstruments();
        Select(cur.Id);
        PushSynthUndo("Reset Instrument", before, CaptureSynthUndoState());
    }

    public void CreateFreeInstrument()
    {
        var before = CaptureSynthUndoState();
        var created = PreviewAudioService.CreateCustomInstrument(Loc.Format("SynthCustomInstName", PreviewAudioService.LastSidInstruments.Count + 1));
        if (created is null)
        {
            _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
            return;
        }
        RefreshInstruments();
        Select(created.Id);
        WorkspaceModeIndex = 0;
        PushSynthUndo("New Instrument", before, CaptureSynthUndoState());
    }

    public InstrumentDef? ImportFromIns(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanImportIns)
            return null;
        var before = CaptureSynthUndoState();
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        var ins = PreviewAudioService.ImportInstrumentFromIns(path, sidModel, ms);
        if (ins is null)
        {
            _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
            return null;
        }
        RefreshInstruments();
        Select(ins.Id);
        WorkspaceModeIndex = 0;
        _session.NotifyMessage(Loc.Format("SynthInsImported", ins.Name, ins.Id));
        PushSynthUndo("Import .INS", before, CaptureSynthUndoState());
        return ins;
    }

    public void ExportSelectedToIns(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Current is not { } cur)
            return;
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        PreviewAudioService.ExportInstrumentToIns(path, cur.Id, sidModel, ms);
        _session.NotifyMessage(Loc.Format("SynthInsExported", Path.GetFileName(path), cur.Id));
    }

    public void ExportInstrumentBank(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        TrackerViewModel.SerializeInstrumentBank(path);
        _session.NotifyStatus(Loc.Format("TrackerExportBankOk", path));
    }

    public int ImportInstrumentBank(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanImportIns)
            return 0;
        var before = CaptureSynthUndoState();
        var (added, skipped) = TrackerViewModel.DeserializeAndApplyInstrumentBank(path);
        if (added > 0)
        {
            RefreshInstruments();
            RebuildStRows();
            _session.MarkDirty();
            _preview.NotifySidInstrumentsRefreshed();
            PushSynthUndo("Import Instrument Bank", before, CaptureSynthUndoState());
            _session.NotifyStatus(skipped > 0
                ? Loc.Format("TrackerImportBankCapReached", added, Gt2Constants.MaxInstruments)
                : Loc.Format("TrackerImportBankOk", added));
        }
        else if (skipped > 0)
        {
            _session.NotifyStatus(Loc.Format("TrackerImportBankCapReached", 0, Gt2Constants.MaxInstruments));
        }
        return added;
    }

    [RelayCommand]
    public async Task ImportBankInteractiveAsync()
    {
        if (!CanImportIns) return;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } top })
            return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.Instance["TrackerImportBankTitle"],
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(Loc.Instance["TrackerPatchBankFileType"]) { Patterns = ["*.chipforge-bank.json", "*.json"] },
                    FilePickerFileTypes.All,
                ],
            });
            string? path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrWhiteSpace(path))
                ImportInstrumentBank(path);
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR importing bank: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ExportBankInteractiveAsync()
    {
        if (!CanExportBank) return;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } top })
            return;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.Instance["TrackerExportBankTitle"],
                DefaultExtension = "chipforge-bank.json",
                SuggestedFileName = "sid_favorites.chipforge-bank.json",
                FileTypeChoices =
                [
                    new FilePickerFileType(Loc.Instance["TrackerPatchBankFileType"]) { Patterns = ["*.chipforge-bank.json", "*.json"] },
                ],
            });
            string? path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                ExportInstrumentBank(path);
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR exporting bank: {ex.Message}");
        }
    }

    public void ImportFromSidFont(SidFontViewModel sidFontVm, bool replaceSelected, bool asVariant = false)
    {
        if (sidFontVm.ActiveTier is not { } tier || sidFontVm.SelectedEntry is not { } entryItem)
            return;
        int? replaceId = replaceSelected ? Selected?.Id : null;
        int? attachGroupId = null;
        InstrumentVariantRule? rule = null;

        if (asVariant && Selected is { } sel)
        {
            var existingRule = PreviewAudioService.GetVariantRule(sel.Id);
            attachGroupId = existingRule?.GroupId > 0 ? existingRule.GroupId : sel.Id;
        }
        if (sidFontVm.ActiveCell is { } cell && (asVariant || PreviewAudioService.GetVariantRule(replaceId ?? 0) is not null))
        {
            var (minP, maxP) = InstrumentVariantRule.RegisterBounds(cell.Register);
            var (minV, maxV) = InstrumentVariantRule.VelocityBounds(cell.VelocityBand);
            var (minD, maxD) = InstrumentVariantRule.DurationBounds(cell.Duration);
            rule = new InstrumentVariantRule
            {
                GroupId = attachGroupId ?? replaceId ?? 0,
                GroupName = Selected?.Name ?? entryItem.Entry.Name,
                MinPitch = minP,
                MaxPitch = maxP,
                MinVelocity = minV,
                MaxVelocity = maxV,
                MinDurationSec = minD,
                MaxDurationSec = maxD,
                Articulation = cell.Articulation is "legato" or "retrigger" ? cell.Articulation : "any",
            };
        }

        var before = CaptureSynthUndoState();
        var ins = PreviewAudioService.ImportOrReplaceFromSidFontTier(
            tier, entryItem.Entry.Name, replaceId, rule, attachGroupId);
        if (ins is null)
            return;
        RefreshInstruments();
        Select(ins.Id);
        WorkspaceModeIndex = 0;
        PushSynthUndo("Import SidFont", before, CaptureSynthUndoState());
    }

    public async Task RefreshLiveSpectrogramAsync()
    {
        _liveSpecCts?.Cancel();
        _liveSpecCts?.Dispose();
        _liveSpecCts = null;

        if (Selected is not { } item)
        {
            LiveSpecVisual = null;
            LiveRefVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }
        var cts = new CancellationTokenSource();
        _liveSpecCts = cts;
        var ct = cts.Token;

        var ins = item.Def;
        var genome = PreviewAudioService.GetInstrumentGenome(ins.Id, ins);
        var filter = PreviewAudioService.GetInstrumentFilter(ins.Id);
        string chip = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        var layer = SidFontLayer.FromNative(in genome, in filter, chip);
        var tier = new SidFontTier
        {
            Kind = filter.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = [chip],
            NeedsFilter = filter.FiltEnabled != 0,
            Layers = [layer],
        };

        string? sf2Path = _session.HasSoundFont ? _session.SoundFontPath : null;
        bool isPerc = ins.IsAutotunedPerc || (ins.BaseProg is int bp && bp >= GmPrograms.PercTimpani);
        int? gmProg = isPerc ? 0 : ResolveGmProgramForInstrument(ins);
        int refPitch = isPerc ? (ResolvePercNoteForInstrument(ins) ?? 38) : 60;

        IsRenderingVisuals = true;
        try
        {
            var (vis, refVis) = await Task.Run(() =>
            {
                var (_, sidVis) = SidFontRenderer.RenderTierMonoAndVisual(tier, 60, 0.85f, 0.85f, ms);
                SidFontVisualRecord? sf2Vis = null;
                if (!string.IsNullOrWhiteSpace(sf2Path) && gmProg is int prog)
                {
                    float[] sf2Mono = SidFontRenderer.RenderSf2ReferenceMono(
                        sf2Path, prog, isPerc, refPitch, 0.85f,
                        SidFontRenderer.DefaultSampleRate, midiVelocity: 96, legato: false);
                    if (sf2Mono.Length > 0)
                        sf2Vis = SidFontVisuals.ComputeVisualRecord(sf2Mono, (int)SidFontRenderer.DefaultSampleRate);
                }
                return (sidVis, sf2Vis);
            }, ct);

            if (!ct.IsCancellationRequested && ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = vis;
                LiveRefVisual = refVis;
                VisualsUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection or SF2 change
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = null;
                LiveRefVisual = null;
                VisualsUpdated?.Invoke();
            }
            _session.NotifyMessage($"ERROR rendering spectrogram: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_liveSpecCts, cts))
                IsRenderingVisuals = false;
        }
    }

    private static int? ResolveGmProgramForInstrument(InstrumentDef ins)
    {
        if (ins.BaseProg is int bp and >= 0 and <= 127)
            return bp;

        foreach (var ev in PreviewAudioService.LastPreviewTimeline)
        {
            if (ev.SidInstId == ins.Id && ev.Prog is >= 0 and <= 127)
                return ev.Prog;
        }

        string name = ins.Name?.Trim() ?? "";
        if (name.Length == 0)
            return null;

        if (name.Length >= 3 && int.TryParse(name.AsSpan(0, 3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int prefixProg)
            && prefixProg is >= 0 and <= 127)
        {
            return prefixProg;
        }

        int? bestProg = null;
        int bestLen = 0;
        for (int p = 0; p < Catalog.GmNames.Length; p++)
        {
            string shortName = Catalog.GmShortName(p);
            if (shortName.Length > bestLen && name.Contains(shortName, StringComparison.OrdinalIgnoreCase))
            {
                bestLen = shortName.Length;
                bestProg = p;
            }
        }
        return bestProg;
    }

    private static int? ResolvePercNoteForInstrument(InstrumentDef ins)
    {
        foreach (var ev in PreviewAudioService.LastPreviewTimeline)
        {
            if (ev.SidInstId == ins.Id && ev.Pitch is >= 27 and <= 87)
                return ev.Pitch;
        }
        return ins.BaseProg switch
        {
            GmPrograms.PercTimpani => 47,
            GmPrograms.PercSnare => 38,
            GmPrograms.PercCymbal => 49,
            GmPrograms.PercHighBell => 56,
            GmPrograms.PercWoodblock => 76,
            GmPrograms.PercShaker => 70,
            GmPrograms.PercTambourine => 54,
            _ => 38,
        };
    }

    public async Task BuildFromSf2Async()
    {
        var progs = new List<int>();
        if (Sf2Prog1 >= 0) progs.Add(Sf2Prog1);
        if (Sf2Prog2 > 0) progs.Add(Sf2Prog2 - 1);
        if (Sf2Prog3 > 0) progs.Add(Sf2Prog3 - 1);
        if (progs.Count == 0) progs.Add(73);
        string name = string.Join("+", progs.Select(p => Catalog.GmShortName(p).Split(' ')[0]));

        bool is6581 = _session.Is6581;
        int ms = _session.Multispeed;
        double bright = _session.Brightness;
        string? sf2 = ProjectSession.NullIfBlank(_session.SoundFontPath);

        var before = CaptureSynthUndoState();
        IsBuildingSf2 = true;
        using var activity = _progress.Begin(
            status: Loc.Format("SynthBuildingSf2Status", name),
            isIndeterminate: true,
            animateScope: true,
            showInTaskbar: false,
            priority: ActivityPriority.Foreground);
        try
        {
            var built = await Task.Run(() => PreviewAudioService.BuildInstrumentFromSf2Progs(sf2, progs.ToArray(), name, is6581, ms, bright));
            if (built is null)
            {
                _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
                return;
            }
            RefreshInstruments();
            Select(built.Id);
            PushSynthUndo("Build SF2 Instrument", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBuildingSf2 = false;
        }
    }

    /// <summary>Renders the SID preview (runs autotune when enabled) and refreshes the instrument list.</summary>
    public async Task AutotuneAllAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing) return;
        var before = CaptureSynthUndoState();
        IsBusy = true;
        try
        {
            if (await _preview.AutotuneAndRefreshAsync())
                PushSynthUndo("Autotune All", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ───────────────────────────── Mix & Filter Optimization ─────────────────────────────

    private sealed class UiMixProgress(Action<MixOptimizationProgress> onReport) : IProgress<MixOptimizationProgress>
    {
        public void Report(MixOptimizationProgress value) => onReport(value);
    }

    public async Task OptimizeMixAndFiltersAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing)
            return;
        if (!_session.TryBuildOptions(out var opts, out string? error) || opts is null)
        {
            _session.NotifyMessage($"ERROR: {error ?? "Invalid conversion options."}");
            return;
        }

        var effort = SelectedMixEffort;
        var cts = new CancellationTokenSource();
        _mixOptCts?.Cancel();
        _mixOptCts?.Dispose();
        _mixOptCts = cts;

        var before = CaptureSynthUndoState();
        IsMixOptimizing = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var activity = _progress.Begin(
            status: Loc.Instance["MixOptStarting"],
            isIndeterminate: false,
            animateScope: true,
            showInTaskbar: true,
            priority: ActivityPriority.Foreground,
            onCancel: CancelMixOptimization);

        var progress = new UiMixProgress(p =>
        {
            if (!ReferenceEquals(_mixOptCts, cts))
                return;
            string stageLabel = FormatMixOptStage(p.Stage);
            int sec = (int)sw.Elapsed.TotalSeconds;
            string statusText = sec > 0
                ? $"{p.Percent} % · {stageLabel} ({sec} s)"
                : $"{p.Percent} % · {stageLabel}";
            activity.Report(status: statusText, percent: p.Percent, isIndeterminate: false);
        });

        bool preferTrackOverrides = PreferTrackOverrides;
        bool useLoadedOnly = UseLoadedInstrumentsOnly && HasInstruments;
        try
        {
            bool cancelled = await Task.Run(() =>
            {
                try
                {
                    PreviewAudioService.RunPostImportMixOptimization(opts, effort, progress, cts.Token, preferTrackOverrides, useLoadedOnly);
                    return false;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return true;
                }
            }, cts.Token);

            if (cancelled || cts.IsCancellationRequested)
            {
                _session.NotifyMessage(Loc.Instance["MixOptCancelled"]);
                return;
            }

            IsMixReportExpanded = true;
            RefreshMixOptimizationState();
            RefreshInstruments();
            await _preview.AutotuneAndRefreshAsync();
            _session.NotifyMessage(MixReportMetricsText);
            PushSynthUndo("Optimize Mix & Filters", before, CaptureSynthUndoState());
        }
        catch (OperationCanceledException)
        {
            _session.NotifyMessage(Loc.Instance["MixOptCancelled"]);
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR in Mix & Filter optimization: {ex.Message}");
        }
        finally
        {
            IsMixOptimizing = false;
            if (ReferenceEquals(_mixOptCts, cts))
                _mixOptCts = null;
            cts.Dispose();
        }
    }

    public void CancelMixOptimization() => _mixOptCts?.Cancel();

    public async Task ResetMixOptimizationOverlayAsync()
    {
        if (IsBusy || IsMixOptimizing)
            return;
        var before = CaptureSynthUndoState();
        IsBusy = true;
        try
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            RefreshMixOptimizationState();
            RefreshInstruments();
            if (_session.HasMidi)
                await _preview.AutotuneAndRefreshAsync();
            PushSynthUndo("Reset Mix Optimization", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task BuildComboSuggestionAsync(ComboSuggestionRowVm? row)
    {
        if (row is null || row.IsApplied || !_session.HasMidi || IsBusy || IsMixOptimizing)
            return;
        if (!_session.TryBuildOptions(out var opts, out string? error) || opts is null)
        {
            _session.NotifyMessage($"ERROR: {error ?? "Invalid conversion options."}");
            return;
        }

        var before = CaptureSynthUndoState();
        var effort = SelectedMixEffort;
        IsBusy = true;
        try
        {
            var built = await Task.Run(
                () => PreviewAudioService.BuildSongLocalCombo(opts, row.Model, effort, CancellationToken.None));
            if (built is null)
            {
                _session.NotifyMessage(Loc.Instance["MixOptComboBuildFailed"]);
                return;
            }

            row.Model = row.Model with { IsApplied = true, BuiltInstrumentId = built.InstrumentId };
            row.IsApplied = true;
            row.BuiltInstrumentId = built.InstrumentId;
            RefreshMixOptimizationState();
            RefreshInstruments();
            Select(built.InstrumentId);
            await _preview.AutotuneAndRefreshAsync();
            _session.NotifyMessage(Loc.Format("MixOptBuiltComboLog", built.InstrumentId, built.Instrument.Name));
            PushSynthUndo("Build Combo", before, CaptureSynthUndoState());
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR building combo instrument: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ExportComboToCustomSidFontAsync(string targetPath, int instId, IReadOnlyList<int>? comboProgs = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return;
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int multispeed = Math.Max(1, _session.Multispeed);
        try
        {
            await Task.Run(() => PreviewAudioService.ExportInstrumentToCustomSidFont(
                targetPath,
                instId,
                sidModel,
                multispeed,
                comboProgs));
            _session.NotifyMessage(Loc.Format("MixOptExportedSidFont", Path.GetFileName(targetPath), instId));
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR exporting .sidfont: {ex.Message}");
        }
    }

    public void RefreshMixOptimizationState()
    {
        var layer = PreviewAudioService.GetActiveMixOptimizationLayer();
        if (layer is not { IsActive: true, Report: { } report })
        {
            HasMixOptimizationOverlay = false;
            MixReportHeaderText = "";
            MixReportMetricsText = "";
            MixStatFiltersValue = "0";
            MixStatVolValue = "0";
            MixStatTiersValue = "0";
            MixStatSubVarsValue = "0";
            MixStatLossValue = FormatLossRange(0.0, 0.0);
            IsMixLossImproved = false;
            MixReportNoSf2Warning = null;
            if (ComboSuggestions.Count > 0)
                ComboSuggestions.Clear();
            OnPropertyChanged(nameof(HasComboSuggestions));
            OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
            OnPropertyChanged(nameof(MixComboSuggestionsLabel));
            return;
        }

        HasMixOptimizationOverlay = true;
        string effortLabel = (layer.Effort ?? "").Trim().ToLowerInvariant() switch
        {
            "standard" => Loc.Instance["MixOptEffortStandard"],
            "thorough" => Loc.Instance["MixOptEffortThorough"],
            _ => Loc.Instance["MixOptEffortFast"],
        };
        MixReportHeaderText = Loc.Format("MixOptReportHeader", effortLabel, report.ElapsedSeconds);
        MixReportMetricsText = Loc.Format(
            "MixOptReportMetrics",
            report.ResolvedFilterConflicts,
            report.ChipVolumeAdjustments,
            report.TierChanges,
            report.UnifiedSubVariants,
            report.BeforeMixLoss,
            report.AfterMixLoss);
        var culture = Loc.Instance.CurrentCulture;
        MixStatFiltersValue = report.ResolvedFilterConflicts.ToString(culture);
        MixStatVolValue = report.ChipVolumeAdjustments.ToString(culture);
        MixStatTiersValue = report.TierChanges.ToString(culture);
        MixStatSubVarsValue = report.UnifiedSubVariants.ToString(culture);
        MixStatLossValue = FormatLossRange(report.BeforeMixLoss, report.AfterMixLoss);
        IsMixLossImproved = report.AfterMixLoss + 0.0005 < report.BeforeMixLoss;
        MixReportNoSf2Warning = report.RanWithSf2 ? null : Loc.Instance["MixOptNoSf2Info"];

        var incoming = report.ComboSuggestions ?? [];
        bool sameIds = ComboSuggestions.Count == incoming.Count;
        if (sameIds)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                if (!string.Equals(ComboSuggestions[i].SuggestionId, incoming[i].SuggestionId, StringComparison.Ordinal))
                {
                    sameIds = false;
                    break;
                }
            }
        }

        if (sameIds)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                var s = incoming[i];
                var row = ComboSuggestions[i];
                row.Model = s;
                row.SavingsBadge = FormatVoiceSavingsBadge(s.EstimatedVoiceSavings);
                row.LocalizedReason = FormatComboReason(s);
                row.IsApplied = s.IsApplied;
                row.BuiltInstrumentId = s.BuiltInstrumentId;
            }
        }
        else
        {
            ComboSuggestions.Clear();
            foreach (var s in incoming)
                ComboSuggestions.Add(new ComboSuggestionRowVm(s, FormatVoiceSavingsBadge(s.EstimatedVoiceSavings), FormatComboReason(s)));
        }

        OnPropertyChanged(nameof(HasComboSuggestions));
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
        OnPropertyChanged(nameof(MixComboSuggestionsLabel));
    }

    private static string FormatLossRange(double before, double after)
    {
        var culture = Loc.Instance.CurrentCulture;
        return $"{before.ToString("F3", culture)} → {after.ToString("F3", culture)}";
    }

    private static string FormatVoiceSavingsBadge(int savings) =>
        savings == 1
            ? Loc.Instance["MixOptVoiceSavingsSingular"]
            : Loc.Format("MixOptVoiceSavingsPlural", savings);

    private static string FormatComboReason(ComboInstrumentSuggestion s)
    {
        if (s.OverlapRatio is not { } overlap)
            return s.Reason;

        string pct = $"{Math.Round(overlap * 100).ToString("0", Loc.Instance.CurrentCulture)} %";
        string voices = FormatVoiceSavingsBadge(s.EstimatedVoiceSavings);
        string core = !string.IsNullOrWhiteSpace(s.MatchedSidFontComboId)
            ? Loc.Format("MixOptComboReasonSidFont", s.MatchedSidFontComboId, pct, voices)
            : s.IsParallelInterval
                ? Loc.Format("MixOptComboReasonParallel", pct, voices)
                : Loc.Format("MixOptComboReasonRhythmic", pct, voices);

        return s.SavesFilterContention
            ? $"{core} · {Loc.Instance["MixOptComboFilterContention"]}"
            : core;
    }

    private static string FormatMixOptStage(string? stage) => (stage ?? "").Trim() switch
    {
        "Stage A" => Loc.Instance["MixOptStageA"],
        "Stage B" => Loc.Instance["MixOptStageB"],
        "Stage C1" => Loc.Instance["MixOptStageC1"],
        "Stage C2" => Loc.Instance["MixOptStageC2"],
        "Stage C3" => Loc.Instance["MixOptStageC3"],
        "Finalize" => Loc.Instance["MixOptStageFinalize"],
        "Done" => Loc.Instance["MixOptStageDone"],
        _ => Loc.Instance["MixOptStarting"],
    };

    // ───────────────────────────── Editor load ─────────────────────────────

    private void LoadEditor(InstrumentDef ins)
    {
        _loading = true;
        try
        {
            IdText = $"#{ins.Id:D2}";
            InstName = ins.Name;
            Attack = (ins.Ad >> 4) & 0x0F;
            Decay = ins.Ad & 0x0F;
            Sustain = (ins.Sr >> 4) & 0x0F;
            Release = ins.Sr & 0x0F;
            FirstWaveText = $"0x{ins.FirstWave:X2}";
            GateTimerText = $"0x{ins.GateTimer:X2}";
            VibDelayText = $"0x{ins.VibDelay:X2}";
            SyncGateAndFirstWaveFlags(ins);
            UpdatePointersText(ins);

            var filt = PreviewAudioService.GetInstrumentFilterData(ins.Id);
            FilterEnabled = filt.Enabled != 0;
            byte modeBits = (byte)(filt.Mode & 0x70);
            if (modeBits == 0 && filt.Enabled != 0 && filt.FtRows is not { Count: > 0 } && (filt.Mode & 0x80) == 0)
                modeBits = 0x10;
            FilterLp = (modeBits & 0x10) != 0;
            FilterBp = (modeBits & 0x20) != 0;
            FilterHp = (modeBits & 0x40) != 0;
            byte mask = (byte)(filt.VoiceMask & 0x0F);
            FilterV1 = (mask & 0x01) != 0;
            FilterV2 = (mask & 0x02) != 0;
            FilterV3 = (mask & 0x04) != 0;
            FilterExt = (mask & 0x08) != 0;
            Cutoff = filt.Cutoff;
            Resonance = Math.Clamp((int)filt.Res, 0, 15);

            var genome = PreviewAudioService.GetInstrumentGenomeData(ins.Id, ins);
            PulseWidth = Math.Clamp((int)genome.PtInit, 0, 4095);
            PulseLfo = Math.Clamp((int)genome.PtLfoSpeed, 0, 64);
            VibratoEnabled = genome.HasVib != 0;
            VibratoDelay = genome.VibDelay;
            // Map GT2 right-shift (7=subtle..2=strong) to intuitive UI depth (1..6, 0=off)
            VibratoDepth = genome.HasVib != 0 && genome.VibShift is >= 2 and <= 7
                ? 8 - genome.VibShift
                : 0;
            VibratoSpeed = genome.HasVib != 0 && genome.VibCmp >= 2
                ? Math.Clamp(genome.VibCmp & 0x7E, 2, 126)
                : 4;
            UpdateRegisterHex(ins);
            RebuildSteps(ins);
            RebuildPtSteps(ins, genome);
            RebuildFtSteps(ins, filt);
            RebuildStRows();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdatePointersText(InstrumentDef ins) =>
        PointersText = PreviewAudioService.GetInstrumentRegressionInfo(ins.Id)
            ?? $"WtPtr:{ins.WtPtr}  PtPtr:{ins.PtPtr}  FtPtr:{ins.FtPtr}  StPtr:{ins.StPtr}";

    private void UpdateRegisterHex(InstrumentDef ins) => RegisterHex = $"AD=${ins.Ad:X2}  SR=${ins.Sr:X2}";

    // ───────────────────────────── Editor → model ─────────────────────────────

    public void CommitName()
    {
        if (_loading || Current is null || string.IsNullOrWhiteSpace(InstName)) return;
        string trimmed = InstName.Trim();
        if (string.Equals(Current.Name, trimmed, StringComparison.Ordinal)) return;
        var before = CaptureSynthUndoState();
        Current.Name = trimmed;
        PreviewAudioService.MarkInstrumentCustomized(Current);
        RefreshInstruments();
        PushSynthUndo("Rename Instrument", before, CaptureSynthUndoState());
    }

    partial void OnAttackChanged(int value) => ApplyAdsr("attack");
    partial void OnDecayChanged(int value) => ApplyAdsr("decay");
    partial void OnSustainChanged(int value) => ApplyAdsr("sustain");
    partial void OnReleaseChanged(int value) => ApplyAdsr("release");

    private void ApplyAdsr(string propKey)
    {
        if (_loading || Current is null) return;
        int a = Math.Clamp(Attack, 0, 15), d = Math.Clamp(Decay, 0, 15), s = Math.Clamp(Sustain, 0, 15), r = Math.Clamp(Release, 0, 15);
        byte nextAd = (byte)((a << 4) | d);
        byte nextSr = (byte)((s << 4) | r);
        if (Current.Ad == nextAd && Current.Sr == nextSr) return;
        var before = CaptureSynthUndoState();
        Current.Ad = nextAd;
        Current.Sr = nextSr;
        PreviewAudioService.MarkInstrumentCustomized(Current);
        UpdateRegisterHex(Current);
        Selected?.NotifyAdsrChanged();
        PushLiveAuditionParamsIfHeld();
        PushSynthCoalesced(propKey, "ADSR", before, CaptureSynthUndoState());
    }

    partial void OnFilterEnabledChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterLpChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterBpChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterHpChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterV1Changed(bool value) => ApplyFilter2(null);
    partial void OnFilterV2Changed(bool value) => ApplyFilter2(null);
    partial void OnFilterV3Changed(bool value) => ApplyFilter2(null);
    partial void OnFilterExtChanged(bool value) => ApplyFilter2(null);
    partial void OnCutoffChanged(double value) => ApplyFilter2("cutoff");
    partial void OnResonanceChanged(double value) => ApplyFilter2("res");

    private void ApplyFilter2(string? coalescePropKey)
    {
        if (_loading || Current is null) return;
        var before = CaptureSynthUndoState();
        byte cutoff = (byte)Math.Clamp((int)Math.Round(Cutoff), 0, 255);
        byte res = (byte)Math.Clamp((int)Math.Round(Resonance), 0, 15);
        byte modeBits = 0;
        if (FilterLp) modeBits |= 0x10;
        if (FilterBp) modeBits |= 0x20;
        if (FilterHp) modeBits |= 0x40;
        byte mode = (byte)(0x80 | modeBits);

        byte mask = 0;
        if (FilterV1) mask |= 0x01;
        if (FilterV2) mask |= 0x02;
        if (FilterV3) mask |= 0x04;
        if (FilterExt) mask |= 0x08;

        var existing = PreviewAudioService.GetInstrumentFilterData(Current.Id);
        List<SidFontWtRow>? nextFtRows = null;
        sbyte? nextFtLoop = null;
        if (existing.FtRows is { Count: > 0 } ftRows)
        {
            nextFtRows = [.. ftRows];
            nextFtLoop = existing.FtLoop;
            byte resMask = (byte)((res << 4) | mask);
            int modeIdx = nextFtRows.FindIndex(r => r.Wave >= 0x80 && r.Wave != Gt2Constants.TableEndJump);
            if (modeIdx >= 0)
            {
                nextFtRows[modeIdx] = new SidFontWtRow(mode, resMask);
            }
            else if (nextFtRows.Count < 15)
            {
                nextFtRows.Insert(0, new SidFontWtRow(mode, resMask));
                modeIdx = 0;
                if (nextFtLoop is >= 0 and var loopIdx)
                    nextFtLoop = (sbyte)Math.Min(loopIdx + 1, nextFtRows.Count - 1);
            }

            if (FilterEnabled)
            {
                int cutIdx = nextFtRows.FindIndex(r => r.Wave == 0x00);
                if (cutIdx >= 0)
                {
                    nextFtRows[cutIdx] = new SidFontWtRow(0x00, cutoff);
                }
                else if (coalescePropKey == "cutoff" && nextFtRows.Count < 15)
                {
                    int insertAt = modeIdx >= 0 ? modeIdx + 1 : 0;
                    nextFtRows.Insert(insertAt, new SidFontWtRow(0x00, cutoff));
                    if (nextFtLoop is >= 0 and var loopIdx && loopIdx >= insertAt)
                        nextFtLoop = (sbyte)Math.Min(loopIdx + 1, nextFtRows.Count - 1);
                }
            }
        }

        var filt = existing with
        {
            Enabled = FilterEnabled ? (byte)1 : (byte)0,
            Mode = mode,
            Cutoff = cutoff,
            Res = res,
            VoiceMask = mask,
            FtLoop = nextFtLoop,
            FtRows = nextFtRows,
        };
        Current.FtPtr = FilterEnabled ? Math.Max(1, Current.FtPtr) : 0;
        Current.IsPerNoteFilter = FilterEnabled;
        _committingTables = true;
        try
        {
            PreviewAudioService.SetInstrumentFilterData(Current.Id, filt);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        RebuildFtSteps(Current, filt);
        PushLiveAuditionParamsIfHeld();
        var after = CaptureSynthUndoState();
        if (coalescePropKey is not null)
            PushSynthCoalesced(coalescePropKey, "Filter", before, after);
        else
            PushSynthUndo("Filter", before, after);
    }

    partial void OnPulseWidthChanged(double value) => ApplyPulse("pw");
    partial void OnPulseLfoChanged(double value) => ApplyPulse("lfo");

    private void ApplyPulse(string propKey)
    {
        if (_loading || Current is null) return;
        var before = CaptureSynthUndoState();
        ushort pw = (ushort)Math.Clamp((int)Math.Round(PulseWidth), 0, 4095);
        byte lfo = (byte)Math.Clamp((int)Math.Round(PulseLfo), 0, 64);
        var existing = PreviewAudioService.GetInstrumentGenomeData(Current.Id, Current);

        List<SidFontWtRow>? nextPtRows = null;
        sbyte? nextPtLoop = null;
        byte nextLfoSpeed = existing.PtLfoSpeed;
        byte nextLfoTicks = existing.PtLfoTicks;

        if (existing.PtRows is { Count: > 0 } ptRows)
        {
            nextPtRows = [.. ptRows];
            nextPtLoop = existing.PtLoop;
            byte pwHi = (byte)(0x80 | ((pw >> 8) & 0x0F));
            byte pwLo = (byte)(pw & 0xFF);
            int pwIdx = nextPtRows.FindIndex(r => r.Wave >= 0x80 && r.Wave != Gt2Constants.TableEndJump);
            if (pwIdx >= 0)
            {
                nextPtRows[pwIdx] = new SidFontWtRow(pwHi, pwLo);
            }
            else if (nextPtRows.Count < 15)
            {
                nextPtRows.Insert(0, new SidFontWtRow(pwHi, pwLo));
                if (nextPtLoop is >= 0 and var loopIdx)
                    nextPtLoop = (sbyte)Math.Min(loopIdx + 1, nextPtRows.Count - 1);
            }

            if (propKey == "lfo")
            {
                nextLfoSpeed = lfo;
                byte lfoTicks = 24;
                int lfoIdx = -1;
                if (nextPtRows.Count >= 2)
                {
                    var a = nextPtRows[^2];
                    var b = nextPtRows[^1];
                    if (a.Wave is >= 1 and < 0x80 && b.Wave == a.Wave
                        && a.Note != 0 && b.Note != 0
                        && ((a.Note + b.Note) & 0xFF) == 0)
                    {
                        lfoIdx = nextPtRows.Count - 2;
                        lfoTicks = a.Wave;
                    }
                }

                if (lfo > 0)
                {
                    nextLfoTicks = lfoTicks;
                    byte spd = Math.Min(lfo, (byte)127);
                    byte negSpd = (byte)((256 - spd) & 0xFF);
                    if (lfoIdx >= 0)
                    {
                        nextPtRows[lfoIdx] = new SidFontWtRow(lfoTicks, spd);
                        nextPtRows[lfoIdx + 1] = new SidFontWtRow(lfoTicks, negSpd);
                    }
                    else if (nextPtRows.Count <= 13)
                    {
                        int insertAt = nextPtRows.Count;
                        nextPtRows.Add(new SidFontWtRow(lfoTicks, spd));
                        nextPtRows.Add(new SidFontWtRow(lfoTicks, negSpd));
                        if (nextPtLoop is null or < 0)
                            nextPtLoop = (sbyte)insertAt;
                    }
                }
                else
                {
                    nextLfoTicks = 0;
                    if (lfoIdx >= 0)
                    {
                        nextPtRows.RemoveRange(lfoIdx, 2);
                        if (nextPtLoop is >= 0 and var loopIdx)
                        {
                            if (nextPtRows.Count == 0)
                                nextPtLoop = null;
                            else if (loopIdx >= lfoIdx)
                                nextPtLoop = -1;
                        }
                    }
                }
            }
        }
        else
        {
            nextLfoSpeed = lfo;
            nextLfoTicks = lfo > 0 ? (byte)24 : (byte)0;
        }

        var updated = existing with
        {
            PtInit = pw,
            PtLfoSpeed = nextLfoSpeed,
            PtLfoTicks = nextLfoTicks,
            PtLoop = nextPtLoop,
            PtRows = nextPtRows,
        };
        Current.PtPtr = (pw > 0 || nextLfoSpeed > 0 || updated.PtAttDelta != 0 || nextPtRows is { Count: > 0 })
            ? Math.Max(1, Current.PtPtr)
            : 0;
        _committingTables = true;
        try
        {
            PreviewAudioService.SetInstrumentGenomeData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        RebuildPtSteps(Current, updated);
        PushLiveAuditionParamsIfHeld();
        PushSynthCoalesced(propKey, "Pulse", before, CaptureSynthUndoState());
    }

    partial void OnVibratoEnabledChanged(bool value)
    {
        if (!_loading && value && VibratoDepth < 1)
        {
            bool prev = _loading;
            _loading = true;
            try { VibratoDepth = 3; }
            finally { _loading = prev; }
        }
        ApplyVibrato(null);
    }
    partial void OnVibratoDelayChanged(double value) => ApplyVibrato("vibdelay");
    partial void OnVibratoDepthChanged(double value) => ApplyVibrato("vibdepth");
    partial void OnVibratoSpeedChanged(double value) => ApplyVibrato("vibspeed");

    private static void SyncInstrumentDefInServiceList(InstrumentDef ins)
    {
        var list = PreviewAudioService.LastSidInstruments;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Id == ins.Id && !ReferenceEquals(list[i], ins))
            {
                list[i].StPtr = ins.StPtr;
                list[i].VibDelay = ins.VibDelay;
            }
        }
    }

    private void ApplyVibrato(string? coalescePropKey)
    {
        if (_loading || Current is null) return;
        var before = CaptureSynthUndoState();
        bool hasVib = VibratoEnabled && VibratoDepth >= 1;
        byte delay = (byte)Math.Clamp((int)Math.Round(VibratoDelay), 0, 255);
        int uiDepth = Math.Clamp((int)Math.Round(VibratoDepth), 0, 6);
        byte gt2Shift = uiDepth > 0 ? (byte)Math.Clamp(8 - uiDepth, 2, 7) : (byte)0;
        int rawSpeed = Math.Clamp((int)Math.Round(VibratoSpeed), 2, 126);
        byte vibCmp = (byte)Math.Clamp(rawSpeed & 0x7E, 2, 126);

        var existing = PreviewAudioService.GetInstrumentGenomeData(Current.Id, Current);
        var updated = existing with
        {
            HasVib = hasVib ? (byte)1 : (byte)0,
            VibDelay = hasVib ? delay : (byte)0,
            VibShift = gt2Shift,
            VibCmp = hasVib ? vibCmp : (byte)0,
        };
        Current.VibDelay = hasVib ? delay : (byte)0;

        _committingTables = true;
        try
        {
            if (hasVib)
            {
                byte stL = (byte)(0x80 | (vibCmp & 0x7E));
                int ptr = PreviewAudioService.EnsureSpeedTableRow(stL, gt2Shift);
                Current.StPtr = ptr > 0 ? ptr : 0;
            }
            else
            {
                var st = PreviewAudioService.GetCustomSpeedTable();
                bool keepsNonVibRow = Current.StPtr >= 1
                    && Current.StPtr <= st.Count
                    && (st[Current.StPtr - 1].L & 0x80) == 0;
                if (!keepsNonVibRow)
                    Current.StPtr = 0;
            }

            SyncInstrumentDefInServiceList(Current);
            PreviewAudioService.SetInstrumentGenomeData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        _loading = true;
        try { VibDelayText = $"0x{Current.VibDelay:X2}"; }
        finally { _loading = false; }
        UpdatePointersText(Current);
        RebuildStRows();
        PushLiveAuditionParamsIfHeld();
        var after = CaptureSynthUndoState();
        if (coalescePropKey is not null)
            PushSynthCoalesced(coalescePropKey, "Vibrato", before, after);
        else
            PushSynthUndo("Vibrato", before, after);
    }

    public void CommitRegisters()
    {
        if (_loading || Current is null) return;
        bool hasFw = TryParseHexByte(FirstWaveText, out byte fw);
        bool hasGt = TryParseHexByte(GateTimerText, out byte gt);
        bool hasVd = TryParseHexByte(VibDelayText, out byte vd);
        bool changed = (hasFw && fw != Current.FirstWave)
            || (hasGt && gt != Current.GateTimer)
            || (hasVd && vd != Current.VibDelay);

        var before = changed ? CaptureSynthUndoState() : null;
        if (hasFw) Current.FirstWave = fw;
        if (hasGt) Current.GateTimer = gt;
        if (hasVd) Current.VibDelay = vd;
        if (changed)
            PreviewAudioService.MarkInstrumentCustomized(Current);
        FirstWaveText = $"0x{Current.FirstWave:X2}";
        GateTimerText = $"0x{Current.GateTimer:X2}";
        VibDelayText = $"0x{Current.VibDelay:X2}";
        SyncGateAndFirstWaveFlags(Current);
        _loading = true;
        try { VibratoDelay = Current.VibDelay; }
        finally { _loading = false; }
        UpdatePointersText(Current);
        if (before is not null)
        {
            PushLiveAuditionParamsIfHeld();
            PushSynthUndo("Registers", before, CaptureSynthUndoState());
        }
    }

    private void SyncGateAndFirstWaveFlags(InstrumentDef ins)
    {
        bool prevLoading = _loading;
        _loading = true;
        try
        {
            HardRestartEnabled = (ins.GateTimer & 0x80) == 0;
            GateOffEnabled = (ins.GateTimer & 0x40) == 0;
            HardRestartTicks = ins.GateTimer & 0x3F;
            OnPropertyChanged(nameof(HardRestartTicksDec));
            FirstWaveTestGate = ins.FirstWave == 0x09;
            FirstWaveLegatoNoReset = ins.FirstWave >= 0xFE;
            _lastActiveFirstWave = ins.FirstWave < 0xFE ? ins.FirstWave : (byte)0x01;
        }
        finally
        {
            _loading = prevLoading;
        }
    }

    partial void OnHardRestartEnabledChanged(bool value) => ApplyGateTimerFlags(null);
    partial void OnGateOffEnabledChanged(bool value) => ApplyGateTimerFlags(null);
    partial void OnHardRestartTicksChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 63);
        if (clamped != value)
        {
            HardRestartTicks = clamped;
            return;
        }
        OnPropertyChanged(nameof(HardRestartTicksDec));
        ApplyGateTimerFlags("hr_ticks");
    }

    private void ApplyGateTimerFlags(string? coalesceKey)
    {
        if (_loading || Current is null) return;
        int ticks = Math.Clamp(HardRestartTicks, 0, 63);
        byte nextGt = (byte)((HardRestartEnabled ? 0x00 : 0x80) | (GateOffEnabled ? 0x00 : 0x40) | ticks);
        if (Current.GateTimer == nextGt) return;
        var before = CaptureSynthUndoState();
        Current.GateTimer = nextGt;
        GateTimerText = $"0x{nextGt:X2}";
        PreviewAudioService.MarkInstrumentCustomized(Current);
        PushLiveAuditionParamsIfHeld();
        var after = CaptureSynthUndoState();
        if (coalesceKey is not null)
            PushSynthCoalesced(coalesceKey, "Hard Restart", before, after);
        else
            PushSynthUndo("Hard Restart", before, after);
    }

    partial void OnFirstWaveTestGateChanged(bool value)
    {
        if (_loading || Current is null) return;
        if (value && FirstWaveLegatoNoReset)
        {
            _loading = true;
            try { FirstWaveLegatoNoReset = false; }
            finally { _loading = false; }
        }
        byte nextFw = value ? (byte)0x09 : (byte)0x01;
        _lastActiveFirstWave = nextFw;
        ApplyFirstWaveByte(nextFw);
    }

    partial void OnFirstWaveLegatoNoResetChanged(bool value)
    {
        if (_loading || Current is null) return;
        if (value)
        {
            _lastActiveFirstWave = Current.FirstWave < 0xFE
                ? Current.FirstWave
                : (FirstWaveTestGate ? (byte)0x09 : (byte)0x01);
            if (FirstWaveTestGate)
            {
                _loading = true;
                try { FirstWaveTestGate = false; }
                finally { _loading = false; }
            }
            ApplyFirstWaveByte(Current.FirstWave >= 0xFE ? Current.FirstWave : (byte)0xFE);
        }
        else
        {
            byte restored = _lastActiveFirstWave < 0xFE
                ? _lastActiveFirstWave
                : (FirstWaveTestGate ? (byte)0x09 : (byte)0x01);
            bool restoreTestGate = restored == 0x09;
            if (FirstWaveTestGate != restoreTestGate)
            {
                _loading = true;
                try { FirstWaveTestGate = restoreTestGate; }
                finally { _loading = false; }
            }
            ApplyFirstWaveByte(restored);
        }
    }

    private void ApplyFirstWaveByte(byte nextFw)
    {
        if (Current is null || Current.FirstWave == nextFw) return;
        var before = CaptureSynthUndoState();
        Current.FirstWave = nextFw;
        FirstWaveText = $"0x{nextFw:X2}";
        PreviewAudioService.MarkInstrumentCustomized(Current);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("FirstWave", before, CaptureSynthUndoState());
    }

    // ───────────────────────────── Wavetable sequencer ─────────────────────────────

    internal static (string Label, byte Wave)[] WaveChoices => BuildWaveChoices();

    private static (string Label, byte Wave)[] BuildWaveChoices()
    {
        var list = new List<(string Label, byte Wave)>
        {
            (Loc.Instance["SynthWaveTri"], 0x11),
            (Loc.Instance["SynthWaveSaw"], 0x21),
            (Loc.Instance["SynthWavePul"], 0x41),
            (Loc.Instance["SynthWaveNoi"], 0x81),
            (Loc.Instance["SynthWaveTs"], 0x31),
            (Loc.Instance["SynthWaveTp"], 0x51),
            (Loc.Instance["SynthWaveSp"], 0x61),
            (Loc.Instance["SynthWaveTsp"], 0x71),
            ("RING · Ring-Mod ($15)", 0x15),
            ("SYNC · Hard-Sync ($23)", 0x23),
            ("TRI+Sync ($13)", 0x13),
            ("TRI+SAW+Ring ($35)", 0x35),
            ("TRI+PUL+Ring ($55)", 0x55),
            ("TRI+Sync+Ring ($17)", 0x17),
            ("TRI Release ($10)", 0x10),
            ("SAW Release ($20)", 0x20),
            ("PUL Release ($40)", 0x40),
            ("NOI Release ($80)", 0x80),
            ("Gate Off ($E0→$00)", 0xE0),
            ("Gate On ($E1→$01)", 0xE1),
            ("TEST · Test-Bit ($E8→$08)", 0xE8),
            ("TEST+Gate ($E9→$09)", 0xE9),
            ("Keep Wave ($00)", 0x00),
        };
        for (byte t = 1; t <= 0x0F; t++)
        {
            string unit = t == 1 ? "Tick" : "Ticks";
            list.Add(($"{Loc.Instance["WtHold"]}: {t} {unit} (${t:X2})", t));
        }
        list.AddRange(
        [
            ("$F1 · Porta Up ($F1)", 0xF1),
            ("$F2 · Porta Down ($F2)", 0xF2),
            ("$F3 · Tone Porta ($F3)", 0xF3),
            ("$F4 · Vibrato ($F4)", 0xF4),
            ("$F5 · Set AD ($F5)", 0xF5),
            ("$F6 · Set SR ($F6)", 0xF6),
            ("$F7 · Set Wave ($F7)", 0xF7),
            ("$F8 · Jump WT ($F8)", 0xF8),
            ("$F9 · Set PT ($F9)", 0xF9),
            ("$FA · Set FT ($FA)", 0xFA),
            ("$FB · Stop/Mask Filter ($FB)", 0xFB),
            ("$FC · Set Cutoff ($FC)", 0xFC),
            ("$FD · Set Master Vol ($FD)", 0xFD),
            ("$FE · Stop WT ($FE)", 0xFE),
        ]);
        return list.ToArray();
    }

    internal static (string Label, byte Note)[] NoteChoices => BuildNoteChoices();

    private static (string Label, byte Note)[] BuildNoteChoices()
    {
        var list = new List<(string, byte)> { (Loc.Instance["SynthNoteUnchanged"], 0x80) };
        for (int st = -12; st <= -1; st++)
            list.Add((Loc.Format("SynthNoteSemiMinus", -st), (byte)((128 + st) & 0x7F)));
        list.Add((Loc.Instance["SynthNoteRoot"], 0x00));
        for (int st = 1; st <= 24; st++)
            list.Add((Loc.Format("SynthNoteSemiPlus", st), (byte)st));
        string[] noteNames = ["C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"];
        for (int midi = 12; midi <= 95; midi++)
        {
            byte gtAbs = (byte)(0x80 + midi);
            list.Add((Loc.Format("SynthNoteFixed", $"{noteNames[midi % 12]}{midi / 12}", $"{gtAbs:X2}"), gtAbs));
        }
        return list.ToArray();
    }

    private static List<string> BuildLoopItems(int count)
    {
        var items = new List<string>(count + 1) { Loc.Instance["WtLoopOff"] };
        for (int i = 1; i <= count; i++)
            items.Add(i.ToString("D2", CultureInfo.InvariantCulture));
        return items;
    }

    private void RebuildSteps(InstrumentDef ins)
    {
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(ins);
        var active = raw.Where(s => s.Wave != 0xFF).ToList();
        int loop = raw.FirstOrDefault(s => s.Wave == 0xFF).Note;
        WtSteps.Clear();
        for (int i = 0; i < active.Count; i++)
            WtSteps.Add(new WtStepVm(this, i, active[i].Wave, active[i].Note));
        foreach (var s in WtSteps) s.RefreshNav();

        bool prev = _loading;
        _loading = true;
        try
        {
            LoopItems = BuildLoopItems(WtSteps.Count);
            LoopIndex = Math.Clamp(loop, 0, WtSteps.Count);
        }
        finally { _loading = prev; }
        UpdateLoopMarkers();
        OnPropertyChanged(nameof(CanAddStep));
    }

    private void UpdateLoopMarkers()
    {
        foreach (var s in WtSteps) s.IsLoopTarget = LoopIndex > 0 && s.Index == LoopIndex - 1;
    }

    internal void CommitSteps(string? coalesceKey = null)
    {
        if (_loading || Current is null) return;
        var merged = WtSteps.Select(s => (s.Wave, s.Note)).ToList();
        merged.Add((0xFF, (byte)Math.Clamp(LoopIndex, 0, WtSteps.Count)));
        var existing = PreviewAudioService.GetInstrumentWavetableSteps(Current);
        if (existing.Select(s => (s.Wave, s.Note)).SequenceEqual(merged))
            return;
        var before = CaptureSynthUndoState();
        PreviewAudioService.SetInstrumentWavetableSteps(Current, merged);
        PushLiveAuditionParamsIfHeld();
        PushTableUndo(coalesceKey, "Wavetable", before, CaptureSynthUndoState());
    }

    partial void OnLoopIndexChanged(int value)
    {
        UpdateLoopMarkers();
        if (_loading || Current is null || value < 0) return;
        var before = CaptureSynthUndoState();
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(Current);
        var active = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        active.Add((0xFF, (byte)value));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, active);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Wavetable Loop", before, CaptureSynthUndoState());
    }

    public void AddStep()
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(Current);
        var active = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        byte loop = raw.FirstOrDefault(s => s.Wave == 0xFF).Note;
        if (active.Count < 15)
            active.Add((0x41, 0x00));
        active.Add((0xFF, loop));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, active);
        RebuildSteps(Current);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Add WT Step", before, CaptureSynthUndoState());
    }

    public void MoveStep(WtStepVm step, int delta)
    {
        if (Current is null) return;
        int i = step.Index, j = i + delta;
        if (j < 0 || j >= WtSteps.Count) return;
        var before = CaptureSynthUndoState();
        var list = WtSteps.Select(s => (s.Wave, s.Note)).ToList();
        (list[i], list[j]) = (list[j], list[i]);
        list.Add((0xFF, (byte)Math.Clamp(LoopIndex, 0, list.Count)));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, list);
        RebuildSteps(Current);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Move WT Step", before, CaptureSynthUndoState());
    }

    private static int AdjustLoopIndexOnDelete(int loopIndex1Based, int deletedIndex0Based, int remainingCount)
    {
        if (loopIndex1Based <= 0 || remainingCount <= 0)
            return 0;
        int deleted1Based = deletedIndex0Based + 1;
        if (deleted1Based < loopIndex1Based)
            return Math.Clamp(loopIndex1Based - 1, 0, remainingCount);
        return Math.Min(loopIndex1Based, remainingCount);
    }

    public void DeleteStep(WtStepVm step)
    {
        if (Current is null || WtSteps.Count <= 1) return;
        var before = CaptureSynthUndoState();
        var list = WtSteps.Where(s => s != step).Select(s => (s.Wave, s.Note)).ToList();
        int loop = AdjustLoopIndexOnDelete(LoopIndex, step.Index, list.Count);
        list.Add((0xFF, (byte)loop));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, list);
        RebuildSteps(Current);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Delete WT Step", before, CaptureSynthUndoState());
    }

    public void ApplyPreset(params (byte Wave, byte Note)[] steps)
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        PreviewAudioService.SetInstrumentWavetableSteps(Current, steps);
        RebuildSteps(Current);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Wavetable Preset", before, CaptureSynthUndoState());
    }

    public void PresetMajor() => ApplyPreset((0x41, 0), (0x41, 4), (0x41, 7), (0xFF, 1));
    public void PresetMinor() => ApplyPreset((0x41, 0), (0x41, 3), (0x41, 7), (0xFF, 1));
    public void PresetOctave() => ApplyPreset((0x21, 0), (0x21, 12), (0xFF, 1));
    public void PresetDrum() => ApplyPreset((0x81, 0), (0x11, 0), (0x11, 0), (0xFF, 0));

    // ───────────────────────────── PTBL / FTBL / STBL Editors ─────────────────────────────

    private static List<SidFontWtRow> MaterializePtRows(InstrumentDef ins, SidFontGenomeData g)
    {
        if (g.PtRows is { Count: > 0 })
            return g.PtRows.Take(15).ToList();
        if (ins.PtPtr <= 0 && !PreviewAudioService.GenomeUsesPulse(g) && g.PtLfoSpeed == 0 && g.PtAttDelta == 0)
            return [];
        ushort pw = (ushort)(g.PtInit & 0x0FFF);
        var rows = new List<SidFontWtRow>(4)
        {
            new((byte)(0x80 | ((pw >> 8) & 0x0F)), (byte)(pw & 0xFF)),
        };
        if (g.PtAttTicks > 0 && g.PtAttDelta != 0)
            rows.Add(new(Math.Clamp(g.PtAttTicks, (byte)1, (byte)127), unchecked((byte)g.PtAttDelta)));
        if (g.PtLfoSpeed > 0 && g.PtLfoTicks >= 2)
        {
            byte spd = Math.Min(g.PtLfoSpeed, (byte)127);
            rows.Add(new(Math.Min(g.PtLfoTicks, (byte)127), spd));
            rows.Add(new(Math.Min(g.PtLfoTicks, (byte)127), (byte)((256 - spd) & 0xFF)));
        }
        return rows;
    }

    private static int ResolveMaterializedPtLoop(InstrumentDef ins, SidFontGenomeData g, int rowCount)
    {
        if (g.PtRows is { Count: > 0 })
            return g.PtLoop is >= 0 and var l && l < rowCount ? l + 1 : 0;
        if (ins.PtPtr <= 0 && !PreviewAudioService.GenomeUsesPulse(g) && g.PtLfoSpeed == 0 && g.PtAttDelta == 0)
            return 0;
        if (g.PtLfoSpeed > 0 && g.PtLfoTicks >= 2)
            return g.PtAttTicks > 0 && g.PtAttDelta != 0 ? 3 : 2;
        return 0;
    }

    private void RebuildPtSteps(InstrumentDef ins, SidFontGenomeData? genome = null)
    {
        var g = genome ?? PreviewAudioService.GetInstrumentGenomeData(ins.Id, ins);
        var rows = MaterializePtRows(ins, g);
        int loop = ResolveMaterializedPtLoop(ins, g, rows.Count);

        PtSteps.Clear();
        for (int i = 0; i < rows.Count; i++)
            PtSteps.Add(new PtStepVm(this, i, rows[i].Wave, rows[i].Note));
        foreach (var s in PtSteps) s.RefreshNav();

        bool prev = _loading;
        _loading = true;
        try
        {
            PtLoopItems = BuildLoopItems(PtSteps.Count);
            PtLoopIndex = Math.Clamp(loop, 0, PtSteps.Count);
        }
        finally { _loading = prev; }
        UpdatePtLoopMarkers();
        OnPropertyChanged(nameof(CanAddPtStep));
    }

    private void UpdatePtLoopMarkers()
    {
        foreach (var s in PtSteps) s.IsLoopTarget = PtLoopIndex > 0 && s.Index == PtLoopIndex - 1;
    }

    internal bool CommitPtSteps(string? coalesceKey = null)
    {
        if (_loading || Current is null) return false;
        var rows = PtSteps.Take(15).Select(s => new SidFontWtRow(s.Left, s.Right)).ToList();
        sbyte ptLoop = PtLoopIndex > 0 && PtLoopIndex <= rows.Count ? (sbyte)(PtLoopIndex - 1) : (sbyte)-1;

        var existing = PreviewAudioService.GetInstrumentGenomeData(Current.Id, Current);
        ushort pwInit = existing.PtInit;
        if (rows.Count > 0 && rows[0].Wave >= 0x80 && rows[0].Wave != Gt2Constants.TableEndJump)
            pwInit = (ushort)(((rows[0].Wave & 0x0F) << 8) | rows[0].Note);
        else if (rows.Count == 0)
            pwInit = 0;

        var nextPtRows = rows.Count > 0 ? rows : null;
        sbyte? nextPtLoop = rows.Count > 0 ? ptLoop : null;
        int nextPtPtr = rows.Count > 0 ? Math.Max(1, Current.PtPtr) : 0;
        if (existing.PtInit == pwInit
            && existing.PtAttTicks == 0
            && existing.PtAttDelta == 0
            && existing.PtLfoTicks == 0
            && existing.PtLfoSpeed == 0
            && existing.PtLoop == nextPtLoop
            && Current.PtPtr == nextPtPtr
            && RowsEqual(existing.PtRows, nextPtRows))
        {
            return false;
        }

        var before = CaptureSynthUndoState();
        var updated = existing with
        {
            PtInit = pwInit,
            PtAttTicks = 0,
            PtAttDelta = 0,
            PtLfoTicks = 0,
            PtLfoSpeed = 0,
            PtRows = nextPtRows,
            PtLoop = nextPtLoop,
        };
        Current.PtPtr = nextPtPtr;

        bool prev = _loading;
        _loading = true;
        try
        {
            PulseWidth = Math.Clamp((int)pwInit, 0, 4095);
            PulseLfo = 0;
        }
        finally { _loading = prev; }

        _committingTables = true;
        try
        {
            PreviewAudioService.SetInstrumentGenomeData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        PushLiveAuditionParamsIfHeld();
        PushTableUndo(coalesceKey, "Pulse Table", before, CaptureSynthUndoState());
        return true;
    }

    partial void OnPtLoopIndexChanged(int value)
    {
        UpdatePtLoopMarkers();
        if (_loading || Current is null || value < 0) return;
        CommitPtSteps();
    }

    public void AddPtStep()
    {
        if (Current is null || PtSteps.Count >= 15) return;
        var rows = PtSteps.Select(s => (s.Left, s.Right)).ToList();
        rows.Add(rows.Count == 0 ? ((byte)0x88, (byte)0x00) : ((byte)0x10, (byte)0x08));
        ApplyPtPreset(PtLoopIndex, rows.ToArray());
    }

    public void MovePtStep(PtStepVm step, int delta)
    {
        if (Current is null) return;
        int i = step.Index, j = i + delta;
        if (j < 0 || j >= PtSteps.Count) return;
        var rows = PtSteps.Select(s => (s.Left, s.Right)).ToList();
        (rows[i], rows[j]) = (rows[j], rows[i]);
        ApplyPtPreset(PtLoopIndex, rows.ToArray());
    }

    public void DeletePtStep(PtStepVm step)
    {
        if (Current is null || PtSteps.Count == 0) return;
        var rows = PtSteps.Where(s => s != step).Select(s => (s.Left, s.Right)).ToList();
        int loop = AdjustLoopIndexOnDelete(PtLoopIndex, step.Index, rows.Count);
        ApplyPtPreset(loop, rows.ToArray());
    }

    public void ApplyPtPreset(int loopStep1Based, params (byte Left, byte Right)[] rows)
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        PtSteps.Clear();
        for (int i = 0; i < Math.Min(15, rows.Length); i++)
            PtSteps.Add(new PtStepVm(this, i, rows[i].Left, rows[i].Right));
        foreach (var s in PtSteps) s.RefreshNav();

        bool prev = _loading;
        _loading = true;
        try
        {
            PtLoopItems = BuildLoopItems(PtSteps.Count);
            PtLoopIndex = Math.Clamp(loopStep1Based, 0, PtSteps.Count);
        }
        finally { _loading = prev; }
        UpdatePtLoopMarkers();
        OnPropertyChanged(nameof(CanAddPtStep));
        bool committed;
        bool prevSuppress = _suppressUndoPush;
        _suppressUndoPush = true;
        try { committed = CommitPtSteps(); }
        finally { _suppressUndoPush = prevSuppress; }
        if (committed)
            PushSynthUndo("Pulse Table", before, CaptureSynthUndoState());
    }

    public void PresetPtInit() => ApplyPtPreset(0, (0x88, 0x00));
    public void PresetPtSlowSweep() => ApplyPtPreset(2, (0x84, 0x00), (0x30, 0x0C), (0x30, 0xF4));
    public void PresetPtFastPwm() => ApplyPtPreset(2, (0x86, 0x00), (0x08, 0x20), (0x08, 0xE0));

    private static List<SidFontWtRow> MaterializeFtRows(InstrumentDef ins, SidFontFilterData f)
    {
        if (f.FtRows is { Count: > 0 })
            return f.FtRows.Take(15).ToList();
        if (f.Enabled == 0 && ins.FtPtr <= 0)
            return [];

        byte mode = (byte)(f.Mode & 0xF0);
        if (mode == 0) mode = Gt2Constants.FilterLp;
        else mode |= 0x80;
        byte mask = (byte)(f.VoiceMask & 0x0F);
        byte resMask = (byte)(((f.Res & 0x0F) << 4) | mask);

        var rows = new List<SidFontWtRow>(5);
        if (f.Stage2Delay > 0)
        {
            bool s1Bypass = (f.Mode & 0x70) == 0;
            rows.Add(new(s1Bypass ? Gt2Constants.FilterLp : mode, (byte)(((f.Res & 0x0F) << 4) | (s1Bypass ? 0 : mask))));
            rows.Add(new(0x00, f.Cutoff));
            rows.Add(new(Math.Clamp(f.Stage2Delay, (byte)1, (byte)32), 0x00));
            bool s2Bypass = (f.Stage2Mode & 0x70) == 0;
            rows.Add(new(s2Bypass ? Gt2Constants.FilterLp : (byte)(0x80 | (f.Stage2Mode & 0x70)), (byte)((f.Stage2ResMask & 0xF0) | (s2Bypass ? 0 : mask))));
            rows.Add(new(0x00, f.Stage2Cutoff));
        }
        else if (f.EnvTicks > 0 && f.EnvStep != 0)
        {
            rows.Add(new(mode, resMask));
            rows.Add(new(0x00, f.EnvStart));
            rows.Add(new(Math.Clamp(f.EnvTicks, (byte)1, (byte)127), unchecked((byte)f.EnvStep)));
            rows.Add(new(0x00, f.Cutoff));
        }
        else
        {
            rows.Add(new(mode, resMask));
            rows.Add(new(0x00, f.Cutoff));
            if (f.EnvTicks > 0 && f.EnvDelta != 0)
                rows.Add(new(Math.Clamp(f.EnvTicks, (byte)1, (byte)127), unchecked((byte)f.EnvDelta)));
            if (f.LfoTicks > 0 && f.LfoSpeed > 0)
            {
                byte t = Math.Clamp(f.LfoTicks, (byte)4, (byte)127);
                byte s = Math.Clamp(f.LfoSpeed, (byte)1, (byte)8);
                rows.Add(new(t, s));
                rows.Add(new(t, (byte)((256 - s) & 0xFF)));
            }
        }
        return rows;
    }

    private static int ResolveMaterializedFtLoop(InstrumentDef ins, SidFontFilterData f, int rowCount)
    {
        if (f.FtRows is { Count: > 0 })
            return f.FtLoop is >= 0 and var l && l < rowCount ? l + 1 : 0;
        if (f.Enabled == 0 && ins.FtPtr <= 0)
            return 0;
        if (f.Stage2Delay == 0 && !(f.EnvTicks > 0 && f.EnvStep != 0) && f.LfoTicks > 0 && f.LfoSpeed > 0)
            return (f.EnvTicks > 0 && f.EnvDelta != 0) ? 4 : 3;
        return 0;
    }

    private void RebuildFtSteps(InstrumentDef ins, SidFontFilterData? filter = null)
    {
        var f = filter ?? PreviewAudioService.GetInstrumentFilterData(ins.Id);
        var rows = MaterializeFtRows(ins, f);
        int loop = ResolveMaterializedFtLoop(ins, f, rows.Count);

        FtSteps.Clear();
        for (int i = 0; i < rows.Count; i++)
            FtSteps.Add(new FtStepVm(this, i, rows[i].Wave, rows[i].Note));
        foreach (var s in FtSteps) s.RefreshNav();

        bool prev = _loading;
        _loading = true;
        try
        {
            FtLoopItems = BuildLoopItems(FtSteps.Count);
            FtLoopIndex = Math.Clamp(loop, 0, FtSteps.Count);
        }
        finally { _loading = prev; }
        UpdateFtLoopMarkers();
        OnPropertyChanged(nameof(CanAddFtStep));
    }

    private void UpdateFtLoopMarkers()
    {
        foreach (var s in FtSteps) s.IsLoopTarget = FtLoopIndex > 0 && s.Index == FtLoopIndex - 1;
    }

    internal bool CommitFtSteps(string? coalesceKey = null)
    {
        if (_loading || Current is null) return false;
        var rows = FtSteps.Take(15).Select(s => new SidFontWtRow(s.Left, s.Right)).ToList();
        sbyte ftLoop = FtLoopIndex > 0 && FtLoopIndex <= rows.Count ? (sbyte)(FtLoopIndex - 1) : (sbyte)-1;

        var existing = PreviewAudioService.GetInstrumentFilterData(Current.Id);
        SidFontFilterData updated;
        bool nextPerNote;
        int nextFtPtr;
        if (rows.Count == 0)
        {
            updated = existing with { Enabled = 0, FtRows = null, FtLoop = null };
            nextPerNote = false;
            nextFtPtr = 0;
        }
        else
        {
            byte mode = existing.Mode;
            byte res = existing.Res;
            byte mask = existing.VoiceMask;
            if (rows[0].Wave >= 0x80 && rows[0].Wave != Gt2Constants.TableEndJump)
            {
                mode = (byte)(rows[0].Wave & 0xF0);
                res = (byte)((rows[0].Note >> 4) & 0x0F);
                mask = (byte)(rows[0].Note & 0x0F);
            }
            byte cutoff = existing.Cutoff;
            if (rows.FirstOrDefault(r => r.Wave == 0x00) is { } cutRow)
                cutoff = cutRow.Note;

            updated = existing with
            {
                Enabled = 1,
                Mode = mode,
                Res = res,
                VoiceMask = mask,
                Cutoff = cutoff,
                FtRows = rows,
                FtLoop = ftLoop,
            };
            nextPerNote = true;
            nextFtPtr = Math.Max(1, Current.FtPtr);
        }

        if (Current.IsPerNoteFilter == nextPerNote
            && Current.FtPtr == nextFtPtr
            && existing.Enabled == updated.Enabled
            && existing.Mode == updated.Mode
            && existing.Res == updated.Res
            && existing.VoiceMask == updated.VoiceMask
            && existing.Cutoff == updated.Cutoff
            && existing.FtLoop == updated.FtLoop
            && RowsEqual(existing.FtRows, updated.FtRows))
        {
            return false;
        }

        var before = CaptureSynthUndoState();
        Current.IsPerNoteFilter = nextPerNote;
        Current.FtPtr = nextFtPtr;

        bool prev = _loading;
        _loading = true;
        try
        {
            FilterEnabled = updated.Enabled != 0;
            FilterLp = (updated.Mode & 0x10) != 0;
            FilterBp = (updated.Mode & 0x20) != 0;
            FilterHp = (updated.Mode & 0x40) != 0;
            byte m = (byte)(updated.VoiceMask & 0x0F);
            FilterV1 = (m & 0x01) != 0;
            FilterV2 = (m & 0x02) != 0;
            FilterV3 = (m & 0x04) != 0;
            FilterExt = (m & 0x08) != 0;
            Cutoff = updated.Cutoff;
            Resonance = Math.Clamp((int)updated.Res, 0, 15);
        }
        finally { _loading = prev; }

        _committingTables = true;
        try
        {
            PreviewAudioService.SetInstrumentFilterData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        PushLiveAuditionParamsIfHeld();
        PushTableUndo(coalesceKey, "Filter Table", before, CaptureSynthUndoState());
        return true;
    }

    partial void OnFtLoopIndexChanged(int value)
    {
        UpdateFtLoopMarkers();
        if (_loading || Current is null || value < 0) return;
        CommitFtSteps();
    }

    public void AddFtStep()
    {
        if (Current is null || FtSteps.Count >= 15) return;
        var rows = FtSteps.Select(s => (s.Left, s.Right)).ToList();
        if (rows.Count == 0)
        {
            rows.Add((0x90, 0x47));
            rows.Add((0x00, 0x80));
        }
        else
        {
            rows.Add((0x08, 0xF8));
        }
        ApplyFtPreset(FtLoopIndex, rows.ToArray());
    }

    public void MoveFtStep(FtStepVm step, int delta)
    {
        if (Current is null) return;
        int i = step.Index, j = i + delta;
        if (j < 0 || j >= FtSteps.Count) return;
        var rows = FtSteps.Select(s => (s.Left, s.Right)).ToList();
        (rows[i], rows[j]) = (rows[j], rows[i]);
        ApplyFtPreset(FtLoopIndex, rows.ToArray());
    }

    public void DeleteFtStep(FtStepVm step)
    {
        if (Current is null || FtSteps.Count == 0) return;
        var rows = FtSteps.Where(s => s != step).Select(s => (s.Left, s.Right)).ToList();
        int loop = AdjustLoopIndexOnDelete(FtLoopIndex, step.Index, rows.Count);
        ApplyFtPreset(loop, rows.ToArray());
    }

    public void ApplyFtPreset(int loopStep1Based, params (byte Left, byte Right)[] rows)
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        FtSteps.Clear();
        for (int i = 0; i < Math.Min(15, rows.Length); i++)
            FtSteps.Add(new FtStepVm(this, i, rows[i].Left, rows[i].Right));
        foreach (var s in FtSteps) s.RefreshNav();

        bool prev = _loading;
        _loading = true;
        try
        {
            FtLoopItems = BuildLoopItems(FtSteps.Count);
            FtLoopIndex = Math.Clamp(loopStep1Based, 0, FtSteps.Count);
        }
        finally { _loading = prev; }
        UpdateFtLoopMarkers();
        OnPropertyChanged(nameof(CanAddFtStep));
        bool committed;
        bool prevSuppress = _suppressUndoPush;
        _suppressUndoPush = true;
        try { committed = CommitFtSteps(); }
        finally { _suppressUndoPush = prevSuppress; }
        if (committed)
            PushSynthUndo("Filter Table", before, CaptureSynthUndoState());
    }

    public void PresetFtLpSweep() => ApplyFtPreset(0, (0x90, 0x47), (0x00, 0xC0), (0x10, 0xFC));
    public void PresetFtBpResonant() => ApplyFtPreset(3, (0xA0, 0x97), (0x00, 0x60), (0x10, 0x04), (0x10, 0xFC));
    public void PresetFtHpCut() => ApplyFtPreset(0, (0xC0, 0x37), (0x00, 0x50));

    private void RebuildStRows()
    {
        var raw = PreviewAudioService.GetCustomSpeedTable();
        int curStPtr = Current?.StPtr ?? 0;
        StRows.Clear();
        for (int i = 0; i < raw.Count; i++)
        {
            int ptr = i + 1;
            StRows.Add(new StRowVm(this, ptr, raw[i].L, raw[i].R, ptr == curStPtr));
        }
        OnPropertyChanged(nameof(CanAddStRow));
    }

    private void RefreshStBoundFlags()
    {
        int curStPtr = Current?.StPtr ?? 0;
        foreach (var row in StRows)
            row.IsBoundToCurrent = row.Ptr == curStPtr;
    }

    internal void CommitStRows(string? coalesceKey = null)
    {
        if (_loading) return;
        var rows = StRows.Take(Gt2Constants.MaxTableRows).Select(r => (r.Left, r.Right)).ToList();
        var existing = PreviewAudioService.GetCustomSpeedTable();
        if (existing.SequenceEqual(rows))
            return;
        var before = CaptureSynthUndoState();
        _committingTables = true;
        try
        {
            PreviewAudioService.SetCustomSpeedTable(rows);
        }
        finally
        {
            _committingTables = false;
        }
        PushTableUndo(coalesceKey, "Speed Table", before, CaptureSynthUndoState());
    }

    public void AddStRow(byte left = 0x84, byte right = 0x04)
    {
        if (StRows.Count >= Gt2Constants.MaxTableRows) return;
        var before = CaptureSynthUndoState();
        var rows = StRows.Select(r => (r.Left, r.Right)).ToList();
        rows.Add((left, right));
        _committingTables = true;
        try
        {
            PreviewAudioService.SetCustomSpeedTable(rows);
        }
        finally
        {
            _committingTables = false;
        }
        RebuildStRows();
        PushSynthUndo("Add ST Row", before, CaptureSynthUndoState());
    }

    private static bool IsWtStPtrCmd(byte wave) => wave is 0xF1 or 0xF2 or 0xF3 or 0xF4;

    private static bool IsPatternStPtrCmd(byte cmd) =>
        cmd is Gt2Constants.CmdPortaUp
            or Gt2Constants.CmdPortaDown
            or Gt2Constants.CmdTonePorta
            or Gt2Constants.CmdVibrato
            or Gt2Constants.CmdFunkTempo;

    private static byte ShiftStPtrOperand(byte ptr, int deletedPtr) =>
        ptr == deletedPtr ? (byte)0 : (ptr > deletedPtr ? (byte)(ptr - 1) : ptr);

    private static bool TryShiftPatternStPtr(byte cmd, byte data, int deletedPtr, out byte nextData)
    {
        if (IsPatternStPtrCmd(cmd) && data >= deletedPtr)
        {
            nextData = ShiftStPtrOperand(data, deletedPtr);
            return true;
        }
        if (deletedPtr == 1 && cmd == Gt2Constants.CmdSetTempo && data <= 1)
        {
            nextData = 6;
            return true;
        }
        nextData = data;
        return false;
    }

    public void DeleteStRow(StRowVm row)
    {
        var before = CaptureSynthUndoState();
        var rows = StRows.Where(r => r != row).Select(r => (r.Left, r.Right)).ToList();

        var affected = new List<(InstrumentDef Ins, SidFontGenomeData? ClearedGenome, List<(byte Wave, byte Note)>? ShiftedWt)>();
        var seenIds = new HashSet<int>();
        bool currentClearedVib = false;
        bool currentWtChanged = false;

        var allInsts = PreviewAudioService.LastSidInstruments.ToList();
        if (Current is { } extraCur && allInsts.All(i => !ReferenceEquals(i, extraCur)))
            allInsts.Add(extraCur);

        foreach (var ins in allInsts)
        {
            SidFontGenomeData? clearedGenome = null;
            bool stPtrChanged = false;
            if (ins.StPtr == row.Ptr)
            {
                var g = PreviewAudioService.GetInstrumentGenomeData(ins.Id, ins);
                bool hadVib = g.HasVib != 0;
                ins.StPtr = 0;
                if (hadVib || ins.VibDelay != 0)
                    ins.VibDelay = 0;
                if (Current is not null && ins.Id == Current.Id && hadVib)
                    currentClearedVib = true;
                if (hadVib)
                    clearedGenome = g;
                stPtrChanged = true;
            }
            else if (ins.StPtr > row.Ptr)
            {
                ins.StPtr--;
                stPtrChanged = true;
            }

            List<(byte Wave, byte Note)>? shiftedWt = null;
            var rawWt = PreviewAudioService.GetInstrumentWavetableSteps(ins);
            if (rawWt.Any(s => IsWtStPtrCmd(s.Wave) && s.Note >= row.Ptr))
            {
                shiftedWt = rawWt
                    .Select(s => IsWtStPtrCmd(s.Wave) && s.Note >= row.Ptr
                        ? (s.Wave, ShiftStPtrOperand(s.Note, row.Ptr))
                        : (s.Wave, s.Note))
                    .ToList();
                if (Current is not null && ins.Id == Current.Id)
                    currentWtChanged = true;
            }

            if ((stPtrChanged || shiftedWt is not null) && seenIds.Add(ins.Id))
                affected.Add((ins, clearedGenome, shiftedWt));
        }

        var arr = GetActiveArrangement();
        var liveSnap = PreviewAudioService.LastTrackerSnapshot;
        bool overridesChanged = false;
        bool arrChanged = false;

        static bool TryGetBaseCell(PreviewTrackerSnapshot? snap, MutableArrangementData? mutArr, int ch, int r, out TrackerRow cell)
        {
            if (snap is not null && ch >= 0 && ch < snap.ChannelRows.Length && r >= 0 && r < snap.ChannelRows[ch].Length)
            {
                cell = snap.ChannelRows[ch][r];
                return true;
            }
            if (mutArr is not null && ch >= 0 && ch < mutArr.ChannelOrders.Count && r >= 0)
            {
                int curRow = 0;
                foreach (var slot in mutArr.ChannelOrders[ch].Slots)
                {
                    if (slot.PatternId < 0 || slot.PatternId >= mutArr.Patterns.Count) continue;
                    var pRows = mutArr.Patterns[slot.PatternId].ToTrackerRows();
                    int reps = Math.Max(1, slot.RepeatCount);
                    int span = pRows.Count * reps;
                    if (r < curRow + span)
                    {
                        cell = pRows[(r - curRow) % pRows.Count];
                        return true;
                    }
                    curRow += span;
                }
            }
            cell = default;
            return false;
        }

        foreach (var ov in _session.TrackerOverrides)
        {
            TrackerRow baseCell = default;
            bool hasBase = !ov.Cmd.HasValue || !ov.Data.HasValue
                ? TryGetBaseCell(liveSnap, arr, ov.Channel, ov.Row, out baseCell)
                : false;
            byte effCmd = ov.Cmd ?? (hasBase ? baseCell.Cmd : (byte)0);
            if (ov.Data is { } ovData)
            {
                if (TryShiftPatternStPtr(effCmd, ovData, row.Ptr, out byte nextOvData))
                {
                    ov.Data = nextOvData;
                    overridesChanged = true;
                }
            }
            else if (ov.Cmd.HasValue && hasBase && TryShiftPatternStPtr(effCmd, baseCell.Data, row.Ptr, out byte nextBaseData))
            {
                ov.Data = nextBaseData;
                overridesChanged = true;
            }
        }

        if (arr is null && !_session.IsStandaloneMode && liveSnap is { Patterns.Count: > 0 })
        {
            bool snapHasRef = liveSnap.Patterns.Any(pat => pat.Any(c => TryShiftPatternStPtr(c.Cmd, c.Data, row.Ptr, out _)));
            if (snapHasRef)
            {
                _session.MutableArrangement = MutableArrangementData.FromPatternsAndOrders(
                    liveSnap.Patterns, liveSnap.ChannelOrders, liveSnap.ChannelLoopOrderIndices);
                arr = _session.MutableArrangement;
            }
        }

        if (arr is { Patterns.Count: > 0 })
        {
            for (int p = 0; p < arr.Patterns.Count; p++)
            {
                var patRows = arr.Patterns[p].ToTrackerRows();
                bool patDirty = false;
                for (int rIdx = 0; rIdx < patRows.Count; rIdx++)
                {
                    var cell = patRows[rIdx];
                    if (TryShiftPatternStPtr(cell.Cmd, cell.Data, row.Ptr, out byte nextCellData))
                    {
                        cell.Data = nextCellData;
                        patRows[rIdx] = cell;
                        patDirty = true;
                    }
                }
                if (patDirty)
                {
                    arr.Patterns[p] = MutablePatternData.FromTrackerRows(patRows);
                    arrChanged = true;
                }
            }
        }

        _committingTables = true;
        try
        {
            PreviewAudioService.SetCustomSpeedTable(rows);
            foreach (var (ins, clearedGenome, shiftedWt) in affected)
            {
                if (clearedGenome is not null)
                {
                    PreviewAudioService.SetInstrumentGenomeData(ins.Id, clearedGenome with
                    {
                        HasVib = 0,
                        VibDelay = 0,
                        VibCmp = 0,
                        VibShift = 0,
                    });
                }
                if (shiftedWt is not null)
                    PreviewAudioService.SetInstrumentWavetableSteps(ins, shiftedWt);
                PreviewAudioService.MarkInstrumentCustomized(ins);
            }
        }
        finally
        {
            _committingTables = false;
        }

        if (arrChanged || overridesChanged)
        {
            _session.SaveCurrentToActiveSubtune();
            if (liveSnap is not null)
            {
                if (arr is { Patterns.Count: > 0 })
                    SyncTrackerSnapshotFromArrangement(liveSnap, arr);
                else if (overridesChanged)
                    TrackerCellOverride.ApplyTo(liveSnap.ChannelRows, _session.TrackerOverrides);
            }
            _session.MarkDirty();
            _session.NotifyTrackerOverridesChanged();
        }

        if (currentClearedVib)
        {
            bool prev = _loading;
            _loading = true;
            try
            {
                VibratoEnabled = false;
                VibratoDelay = 0;
                VibDelayText = "0x00";
            }
            finally { _loading = prev; }
        }

        if (Current is not null)
        {
            if (currentWtChanged)
                RebuildSteps(Current);
            UpdatePointersText(Current);
        }
        RebuildStRows();
        if (arrChanged || overridesChanged)
            _preview.NotifySidInstrumentsRefreshed();
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Delete ST Row", before, CaptureSynthUndoState());
    }

    public void PresetStVib() => AddStRow(0x84, 0x04);
    public void PresetStPorta() => AddStRow(0x00, 0x18);
    public void PresetStSwing() => AddStRow(0x08, 0x04);

    public void BindStRowToCurrent(StRowVm row)
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        Current.StPtr = row.Ptr;
        var existing = PreviewAudioService.GetInstrumentGenomeData(Current.Id, Current);
        SidFontGenomeData updated;
        bool isCalcVib = (row.Left & 0x80) != 0;
        if (isCalcVib)
        {
            byte cmp = (byte)Math.Clamp(row.Left & 0x7E, 2, 126);
            byte shift = (byte)Math.Clamp(row.Right & 0x07, 2, 7);
            updated = existing with
            {
                HasVib = 1,
                VibCmp = cmp,
                VibShift = shift,
            };
        }
        else
        {
            updated = existing with
            {
                HasVib = 0,
                VibCmp = 0,
                VibShift = 0,
            };
        }

        _loading = true;
        try
        {
            VibratoEnabled = isCalcVib;
            if (isCalcVib)
            {
                VibratoDepth = 8 - updated.VibShift;
                VibratoSpeed = updated.VibCmp;
            }
        }
        finally { _loading = false; }

        _committingTables = true;
        try
        {
            SyncInstrumentDefInServiceList(Current);
            PreviewAudioService.SetInstrumentGenomeData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        RefreshStBoundFlags();
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("Bind ST Row", before, CaptureSynthUndoState());
    }

    // ───────────────────────────── Audition ─────────────────────────────

    private static InstrumentDef? ResolveComboRoot(InstrumentDef? ins)
    {
        if (ins is null)
            return null;
        if (ins.ExtraLayers is { Count: > 0 } || ins.DualLayerInstId > 0)
            return ins;
        return PreviewAudioService.LastSidInstruments.FirstOrDefault(p =>
            p.DualLayerInstId == ins.Id || (p.ExtraLayers?.Any(e => e.InstId == ins.Id) ?? false));
    }

    public void Audition(int midi, float autoReleaseSec = 0.0f, float? velocityOverride = null)
    {
        if (Current is null) return;
        int clamped = Math.Clamp(midi, 24, 96);
        if (autoReleaseSec <= 0.0f)
            _heldAuditionNotes.Add(clamped);

        int velMidi = velocityOverride is { } vo
            ? Math.Clamp((int)Math.Round(vo * 127.0f), 1, 127)
            : AuditionVelocity;
        float velNorm = Math.Clamp(velocityOverride ?? (AuditionVelocity / 127.0f), 0.0f, 1.0f);

        int resolvedId = PreviewAudioService.ResolveVariantInstrumentId(Current.Id, clamped, velMidi, 0.75f, false);
        var all = PreviewAudioService.LastSidInstruments;
        var resolvedDef = all.FirstOrDefault(i => i.Id == resolvedId) ?? Current;

        if (!AuditionSelectedLayerOnly && ResolveComboRoot(resolvedDef) is { } comboRoot)
        {
            var layers = new List<(InstrumentDef Ins, float DetuneCents, byte LayerVol)>
            {
                (comboRoot, 0.0f, (byte)15)
            };
            if (comboRoot.ExtraLayers is { Count: > 0 } extra)
            {
                foreach (var ex in extra)
                {
                    if (all.FirstOrDefault(i => i.Id == ex.InstId) is { } subDef)
                        layers.Add((subDef, ex.DetuneCents, ex.LayerVol));
                }
            }
            else if (comboRoot.DualLayerInstId > 0 && all.FirstOrDefault(i => i.Id == comboRoot.DualLayerInstId) is { } dualDef)
            {
                layers.Add((dualDef, 0.0f, (byte)15));
            }
            PreviewAudioService.AuditionSidInstrumentLayers(layers, clamped, _session.Is6581, _session.Multispeed, autoReleaseSec, velNorm);
            return;
        }

        PreviewAudioService.AuditionSidInstrument(resolvedDef, clamped, _session.Is6581, _session.Multispeed, autoReleaseSec, velNorm);
    }

    public void HandleMidiNoteOn(int midiPitch, int velocity = 127)
    {
        if (Current is null) return;
        int clamped = Math.Clamp(midiPitch, 24, 96);
        _heldMidiNotes.Add(clamped);
        float velNorm = Math.Clamp(velocity / 127.0f, 0.0f, 1.0f);
        Audition(clamped, autoReleaseSec: 0.0f, velocityOverride: velNorm);
        MidiHeldNoteChanged?.Invoke(clamped, true);
    }

    public void HandleMidiNoteOff(int midiPitch)
    {
        int clamped = Math.Clamp(midiPitch, 24, 96);
        _heldMidiNotes.Remove(clamped);
        ReleaseNote(clamped);
        MidiHeldNoteChanged?.Invoke(clamped, false);
    }

    public void ReleaseAllMidiNotes()
    {
        if (_heldMidiNotes.Count == 0) return;
        foreach (int p in _heldMidiNotes.ToList())
        {
            _heldAuditionNotes.Remove(p);
            PreviewAudioService.ReleaseAuditionNote(p);
            MidiHeldNoteChanged?.Invoke(p, false);
        }
        _heldMidiNotes.Clear();
    }

    public void ReleaseNote(int midi)
    {
        int clamped = Math.Clamp(midi, 24, 96);
        _heldAuditionNotes.Remove(clamped);
        _heldMidiNotes.Remove(clamped);
        PreviewAudioService.ReleaseAuditionNote(clamped);
    }

    public void ReleaseAllAuditionNotes()
    {
        ReleaseAllMidiNotes();
        _heldAuditionNotes.Clear();
        PreviewAudioService.ReleaseAudition();
    }

    public static void ReleaseAuditionNote(int midi) => PreviewAudioService.ReleaseAuditionNote(midi);

    public static void ReleaseAudition() => PreviewAudioService.ReleaseAudition();

    internal static bool TryParseHexByte(string? text, out byte value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        else if (s.StartsWith('$')) s = s[1..];
        return byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
