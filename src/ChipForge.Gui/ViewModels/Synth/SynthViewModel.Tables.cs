using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.ViewModels;

public sealed partial class SynthViewModel
{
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
