using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;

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
