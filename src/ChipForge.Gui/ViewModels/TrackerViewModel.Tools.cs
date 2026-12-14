using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed record TrackerCommandItem(string Id, string Title, string Shortcut, string Category);

public sealed partial class DrumStepVm : ObservableObject
{
    public int StepIndex { get; init; }
    [ObservableProperty] private bool _isActive;
    public bool IsBeatStart => (StepIndex % 4) == 0;
}

public sealed partial class DrumTrackRowVm : ObservableObject
{
    public required string Name { get; init; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstTag))]
    private int _instId = 28;
    public byte DefaultGt2Note { get; init; }
    public ObservableCollection<DrumStepVm> Steps { get; } = [];
    public string InstTag => $"#{InstId:X2} · {Gt2Formatter.FormatNote(DefaultGt2Note)}";
}

public sealed partial class TrackerViewModel
{
    public ObservableCollection<TrackerCommandItem> FilteredCommands { get; } = [];
    public ObservableCollection<DrumTrackRowVm> DrumTracks { get; } = [];
    public ObservableCollection<SidVoiceRegisterVm> InspectorVoices { get; } =
    [
        new SidVoiceRegisterVm { VoiceIndex = 0, VoiceHeader = "V1 · $D400–$D406" },
        new SidVoiceRegisterVm { VoiceIndex = 1, VoiceHeader = "V2 · $D407–$D40D" },
        new SidVoiceRegisterVm { VoiceIndex = 2, VoiceHeader = "V3 · $D40E–$D414" },
    ];

    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandSearchText = "";
    [ObservableProperty] private bool _isFindReplaceOpen;
    [ObservableProperty] private string _findInstHex = "01";
    [ObservableProperty] private string _replaceInstHex = "03";
    [ObservableProperty] private bool _findCurrentVoiceOnly;
    [ObservableProperty] private bool _isShortcutsHelpOpen;
    [ObservableProperty] private bool _showDrumSequencer;
    [ObservableProperty] private bool _hasFallbackDrumInstruments;
    [ObservableProperty] private string _inspectorChipAddr = "$D400";
    [ObservableProperty] private string _inspectorSourceTag = "SNAP";
    [ObservableProperty] private bool _isInspectorLive;
    [ObservableProperty] private string _inspectorCutLoHex = "$00";
    [ObservableProperty] private string _inspectorCutHiHex = "$00";
    [ObservableProperty] private string _inspectorCut11Text = "$000";
    [ObservableProperty] private string _inspectorResFiltHex = "$00";
    [ObservableProperty] private string _inspectorResText = "0";
    [ObservableProperty] private string _inspectorFiltVoicesText = "OFF";
    [ObservableProperty] private string _inspectorModeVolHex = "$0F";
    [ObservableProperty] private string _inspectorFilterModeText = "OFF";
    [ObservableProperty] private string _inspectorMasterVolText = "$F";

    public bool IsAnyOverlayOpen => IsCommandPaletteOpen || IsFindReplaceOpen || IsShortcutsHelpOpen;

    public string DrumWriteBarTip => HasFallbackDrumInstruments
        ? Loc.Instance["TrackerDrumFallbackTip"]
        : Loc.Instance["TrackerDrumWriteBarTip"];

    partial void OnIsCommandPaletteOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyOverlayOpen));
    partial void OnIsFindReplaceOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyOverlayOpen));
    partial void OnIsShortcutsHelpOpenChanged(bool value) => OnPropertyChanged(nameof(IsAnyOverlayOpen));
    partial void OnHasFallbackDrumInstrumentsChanged(bool value) => OnPropertyChanged(nameof(DrumWriteBarTip));

    private void RebuildInstrumentCards()
    {
        Instruments.Clear();
        if (Snapshot is not { } snap || !HasSnapshot)
            return;

        var counts = snap.CountInstrumentTriggers();
        var list = snap.Instruments.OrderBy(i => i.Id).ToList();
        bool anyUsed = counts.Values.Any(v => v > 0);
        foreach (var ins in list)
        {
            counts.TryGetValue(ins.Id, out int trig);
            if (!ShowAllInstruments && anyUsed && trig == 0)
                continue;

            byte firstWave = ins.WtPtr > 0 && ins.WtPtr <= snap.Tables.WtL.Count
                ? snap.Tables.WtL[ins.WtPtr - 1]
                : ins.FirstWave;
            var accent = Catalog.TraceColor((ins.Id - 1) % 9);
            Instruments.Add(new TrackerInstrumentCard
            {
                Id = ins.Id,
                IdHex = $"{ins.Id:X2}",
                Name = ins.Name,
                WaveTag = Gt2Formatter.FormatWaveShort(firstWave),
                AdsrText = $"{ins.Ad:X2}·{ins.Sr:X2}",
                TriggerCount = trig,
                AccentColor = accent,
                IsSelected = ins.Id == FocusedInstrumentId,
            });
        }
    }

    private static void PopulateTablePreview(
        ObservableCollection<TrackerTableRow> target,
        List<byte> left,
        List<byte> right,
        int startPtr1Based,
        bool isWave,
        bool isFilter)
    {
        target.Clear();
        if (startPtr1Based <= 0 || startPtr1Based > left.Count)
            return;

        int idx = startPtr1Based;
        int guard = 0;
        while (idx >= 1 && idx <= left.Count && guard++ < 16)
        {
            byte l = left[idx - 1];
            byte r = idx <= right.Count ? right[idx - 1] : (byte)0;
            string meaning;
            if (l == Gt2Constants.TableEndJump)
            {
                meaning = r == 0 ? Loc.Instance["TrackerTblStop"] : Loc.Format("TrackerTblJump", $"{r:X2}");
                target.Add(new TrackerTableRow($"{idx:X2}", $"{l:X2}", $"{r:X2}", meaning));
                break;
            }
            if (isWave)
            {
                string w = l is >= 0x01 and <= 0x0F ? Loc.Format("TrackerTblHold", l) : Gt2Formatter.FormatWaveShort(l);
                string n = r == 0 ? "+0" : (r < 0x60 ? $"+{r}" : (r >= 0x80 ? $"Abs ${r:X2}" : $"${r:X2}"));
                meaning = $"{w} · {n}";
            }
            else if (isFilter)
            {
                meaning = l >= 0x80
                    ? $"{Gt2Formatter.FormatFilterMode(l)} · Res {(r >> 4) & 0xF:X1}"
                    : (l == 0 ? $"Cutoff ${r:X2}" : $"Sweep {l}t Δ{(sbyte)r:+#;-#;0}");
            }
            else
            {
                meaning = l >= 0x80
                    ? $"Set PW ${((l & 0x0F) << 8) | r:X3}"
                    : $"Mod {l}t Δ{(sbyte)r:+#;-#;0}";
            }
            target.Add(new TrackerTableRow($"{idx:X2}", $"{l:X2}", $"{r:X2}", meaning));
            idx++;
        }
    }

    public Task ToggleVoiceMuteAsync(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count)
            return Task.CompletedTask;
        _preview.Channels[ch].IsEnabled = !_preview.Channels[ch].IsEnabled;
        VisualsChanged?.Invoke();
        return Task.CompletedTask;
    }

    public Task SoloVoiceAsync(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count)
            return Task.CompletedTask;
        bool alreadySolo = _preview.Channels.All(c => c.Index == ch ? c.IsEnabled : !c.IsEnabled);
        for (int i = 0; i < _preview.Channels.Count; i++)
            _preview.Channels[i].IsEnabled = alreadySolo || i == ch;
        VisualsChanged?.Invoke();
        return Task.CompletedTask;
    }

    public bool IsVoiceMuted(int ch)
        => _preview.IsSidPreview && ch >= 0 && ch < _preview.Channels.Count && !_preview.Channels[ch].IsEnabled;

    // ───────────────────────────── Scale & Chord Composition Helpers ─────────────────────────────

    /// <summary>
    /// Harmonizes all notes in the current selection (or cursor row) onto the sibling voices of the same SID chip.
    /// mode: 0 = Diatonic Triad (V+1, V+2), 1 = Medieval Fifth Bordun (+7 st on next voice), 2 = Octave Bass (-12 st on V3 of chip).
    /// </summary>
    public void ApplyCompositionHelper(int mode)
    {
        if (Snapshot is not { } snap) return;
        var (r0, r1, c0, _) = GetEffectiveSelectionRange();
        int srcCh = Math.Clamp(c0, 0, snap.TotalVoices - 1);
        int chipBase = (srcCh / 3) * 3;
        int sibling1 = chipBase + ((srcCh - chipBase + 1) % 3);
        int sibling2 = chipBase + ((srcCh - chipBase + 2) % 3);
        int bassVoice = chipBase + 2;

        PushUndoState();
        bool any = false;
        int mask = CurrentScalePitchMask;

        for (int r = r0; r <= r1; r++)
        {
            if (r < 0 || r >= snap.TotalRows) continue;
            var src = snap.ChannelRows[srcCh][r];
            if (src.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax) continue;

            byte inst = src.Inst > 0 ? src.Inst : (byte)Math.Clamp(FocusedInstrumentId > 0 ? FocusedInstrumentId : 1, 1, Gt2Constants.MaxInstruments);

            if (mode == 0) // Triad across the 3 voices of this SID chip
            {
                int third = FindDiatonicStep(src.Note, 2, mask, fallbackSemitones: 4);
                int fifth = FindDiatonicStep(src.Note, 4, mask, fallbackSemitones: 7);
                var ov1 = GetOrCreateOverride(sibling1, r);
                ov1.Note = (byte)Math.Clamp(third, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ov1.Inst = inst;
                var ov2 = GetOrCreateOverride(sibling2, r);
                ov2.Note = (byte)Math.Clamp(fifth, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ov2.Inst = inst;
                any = true;
            }
            else if (mode == 1) // Fifth / Bordun (+7 st) on sibling voice
            {
                var ov1 = GetOrCreateOverride(sibling1, r);
                ov1.Note = (byte)Math.Clamp(src.Note + 7, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ov1.Inst = inst;
                any = true;
            }
            else if (mode == 2) // Octave Bass (-12 st) on V3 of chip
            {
                int targetCh = srcCh == bassVoice ? sibling1 : bassVoice;
                var ovB = GetOrCreateOverride(targetCh, r);
                ovB.Note = (byte)Math.Clamp(src.Note - 12, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                ovB.Inst = inst;
                any = true;
            }
        }

        if (any)
            CommitLiveEdit(advanceRow: false, "Harmonize");
        else
            DiscardPendingUndo();
    }

    public void AuditionInstrumentById(int instId)
    {
        if (Snapshot?.FindInstrument(instId) is { } ins)
            PreviewAudioService.AuditionSidInstrument(ins, 60, _session.Is6581, _session.Multispeed, 0.35f);
    }

    public void ApplyFxPreset(byte cmd, byte data)
    {
        if (cmd == Gt2Constants.CmdVibrato && data > 0)
        {
            if ((Snapshot?.Tables.StL.Count ?? 0) < data || (Snapshot!.Tables.StL[data - 1] & 0x80) == 0)
            {
                int hi = (data >> 4) & 0x0F;
                int lo = data & 0x0F;
                byte stL = (byte)(0x80 | Math.Clamp(Math.Max(1, hi) * 2, 2, 126));
                byte stR = (byte)Math.Clamp(8 - Math.Clamp(lo, 1, 6), 2, 7);
                int ptr = PreviewAudioService.EnsureSpeedTableRow(stL, stR);
                if (ptr > 0)
                    data = (byte)ptr;
            }
        }
        else if (cmd is Gt2Constants.CmdPortaUp or Gt2Constants.CmdPortaDown && data > 0)
        {
            int ptr = PreviewAudioService.EnsureSpeedTableRow(0x00, data);
            if (ptr > 0)
                data = (byte)ptr;
        }
        else if (cmd == Gt2Constants.CmdSetFilterPtr && data > 0)
        {
            if ((Snapshot?.Tables.FtL.Count ?? 0) < data)
            {
                int ptr = PreviewAudioService.EnsureFilterTableEntry(_session.Is6581);
                if (ptr > 0)
                    data = (byte)ptr;
            }
        }
        else if (cmd == Gt2Constants.CmdFunkTempo && data > 0)
        {
            int ptr = PreviewAudioService.EnsureSpeedTableRow(0x08, 0x04);
            if (ptr > 0)
                data = (byte)ptr;
        }

        SyncCustomTablesToSnapshot();
        EditSetFx(cmd, data);
    }

    private void SyncCustomTablesToSnapshot()
    {
        if (Snapshot is not { Tables: { } tbl })
            return;
        var st = PreviewAudioService.GetCustomSpeedTable();
        if (st.Count > 0)
        {
            tbl.StL.Clear();
            tbl.StR.Clear();
            foreach (var (l, r) in st)
            {
                tbl.StL.Add(l);
                tbl.StR.Add(r);
            }
        }
        var ft = PreviewAudioService.GetCustomFilterTable();
        if (ft.Count > 0)
        {
            tbl.FtL.Clear();
            tbl.FtR.Clear();
            foreach (var (l, r) in ft)
            {
                tbl.FtL.Add(l);
                tbl.FtR.Add(r);
            }
        }
    }

    /// <summary>
    /// Applies groove/expression helpers to the selected range:
    /// 0 = Beat Dynamics Humanize (SR accent on beat 1/3, softer offbeats),
    /// 1 = Legato Chain (300 Tone-Porta on consecutive notes),
    /// 2 = Swing Funk-Tempo (E01 on start row).
    /// </summary>
    public void ApplyGrooveHelper(int mode)
    {
        if (Snapshot is not { } snap) return;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();
        int barRows = Math.Max(4, snap.BarRows);
        int beatRows = Math.Max(1, snap.BeatRows);

        PushUndoState();
        bool any = false;

        if (mode == 2) // Swing Funk-Tempo
        {
            int swingPtr = PreviewAudioService.EnsureSpeedTableRow(0x08, 0x04);
            SyncCustomTablesToSnapshot();
            var ov = GetOrCreateOverride(c0, r0);
            ov.Cmd = Gt2Constants.CmdFunkTempo;
            ov.Data = (byte)(swingPtr > 0 ? swingPtr : 1);
            any = true;
        }
        else
        {
            for (int ch = c0; ch <= c1; ch++)
            {
                if (ch < 0 || ch >= snap.TotalVoices) continue;
                bool seenFirstNote = false;
                for (int r = r0; r <= r1; r++)
                {
                    if (r < 0 || r >= snap.TotalRows) continue;
                    var cur = snap.ChannelRows[ch][r];
                    if (cur.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                    {
                        if (cur.Note == Gt2Constants.NoteKeyOff) seenFirstNote = false;
                        continue;
                    }

                    if (mode == 0) // Beat dynamics accentuation via CmdSetSr (6xy)
                    {
                        int inBar = r % barRows;
                        byte srData = inBar == 0 ? (byte)0xE6
                            : (inBar == barRows / 2 ? (byte)0xC6
                            : ((inBar % beatRows) == 0 ? (byte)0xA6 : (byte)0x76));
                        var ov = GetOrCreateOverride(ch, r);
                        ov.Cmd = Gt2Constants.CmdSetSr;
                        ov.Data = srData;
                        any = true;
                    }
                    else if (mode == 1) // Legato chain (300)
                    {
                        if (seenFirstNote)
                        {
                            var ov = GetOrCreateOverride(ch, r);
                            ov.Cmd = Gt2Constants.CmdTonePorta;
                            ov.Data = 0x00;
                            any = true;
                        }
                        seenFirstNote = true;
                    }
                }
            }
        }

        if (any)
            CommitLiveEdit(advanceRow: false, "Groove");
        else
            DiscardPendingUndo();
    }

    /// <summary>
    /// Packs a multi-voice chord on the selected row (or selected block) into a classic C64
    /// 1-voice Wavetable Arpeggio instrument, freeing up the other SID voices.
    /// </summary>
    public bool PackSelectionToSingleVoiceArpeggio()
    {
        if (Snapshot is not { } snap) return false;
        var (r0, r1, c0, c1) = GetEffectiveSelectionRange();

        // Collect unique pitches across selected channels at r0 (or across [r0..r1] if single channel)
        var notes = new List<(int Ch, int Row, byte Note)>();
        for (int r = r0; r <= r1; r++)
        {
            if (r < 0 || r >= snap.TotalRows) continue;
            for (int ch = c0; ch <= c1; ch++)
            {
                if (ch < 0 || ch >= snap.TotalVoices) continue;
                byte n = snap.ChannelRows[ch][r].Note;
                if (n is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    notes.Add((ch, r, n));
            }
        }

        var distinctPitches = notes.Select(x => (int)x.Note).Distinct().OrderBy(x => x).ToList();
        if (distinctPitches.Count < 2)
            return false;

        int root = distinctPitches[0];
        var intervals = distinctPitches.Skip(1).Take(3).Select(p => Math.Clamp(p - root, 1, 24)).ToList();
        string arpLabel = intervals switch
        {
            [4, 7] => Loc.Instance["TrackerArpMajor"],
            [3, 7] => Loc.Instance["TrackerArpMinor"],
            [3, 7, 10] => "Arp m7",
            [4, 7, 11] => "Arp Maj7",
            [7] => Loc.Instance["TrackerArpFifth"],
            _ => $"Arp +{string.Join("/", intervals)}",
        };

        _session.EnsureTrackerBaselineArrangement(snap);
        var before = _session.CaptureTrackerState(includeInstruments: true);

        var arpInst = PreviewAudioService.CreateCustomInstrument(arpLabel);
        if (arpInst is null)
        {
            _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
            return false;
        }
        arpInst.Ad = 0x19;
        arpInst.Sr = 0xC8;
        var wtSteps = new List<(byte Wave, byte Note)> { (0x41, 0x00) };
        foreach (int iv in intervals)
            wtSteps.Add((0x41, (byte)iv));
        PreviewAudioService.SetInstrumentWavetableSteps(arpInst, wtSteps);

        _pendingEditedCells.Clear();
        // Place root + new arp instrument on (c0, r0) and clear the chord notes on sibling channels
        var ovRoot = GetOrCreateOverride(c0, r0);
        ovRoot.Note = (byte)root;
        ovRoot.Inst = (byte)Math.Clamp(arpInst.Id, 1, Gt2Constants.MaxInstruments);
        foreach (var (ch, r, _) in notes)
        {
            if (ch == c0 && r == r0) continue;
            var ovClr = GetOrCreateOverride(ch, r);
            ovClr.Note = Gt2Constants.NoteRest;
            ovClr.Inst = 0;
        }

        FocusInstrument(arpInst.Id);
        RebuildInstrumentCards();
        CommitLiveEdit(advanceRow: false, undoLabel: null);
        var after = _session.CaptureTrackerState(includeInstruments: true);
        if (!_session.UndoHistory.IsRestoring)
        {
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Pack Arpeggio",
                undo: () => _session.RestoreTrackerState(before),
                redo: () => _session.RestoreTrackerState(after)));
        }
        AuditionInstrumentById(arpInst.Id);
        return true;
    }

    public sealed record SavedPatchEntry(
        string Name,
        byte Ad,
        byte Sr,
        byte GateTimer,
        byte FirstWave,
        byte VibDelay,
        List<SidFontWtRow> WtSteps,
        int StPtr = 0,
        List<SidFontWtRow>? StRows = null,
        int? BaseProg = null,
        SidFontGenomeData? Genome = null,
        SidFontFilterData? Filter = null);

    internal static void SerializeInstrumentBank(string path)
    {
        var st = PreviewAudioService.GetCustomSpeedTable();
        List<SidFontWtRow>? stRows = st.Count > 0
            ? st.Select(r => new SidFontWtRow(r.L, r.R)).ToList()
            : null;
        var list = new List<SavedPatchEntry>();
        foreach (var ins in PreviewAudioService.LastSidInstruments)
        {
            var snap = PreviewAudioService.ExportInstrumentPatch(ins);
            bool usesSt = ins.StPtr > 0
                || snap.Wavetable.Any(w => w.Wave is 0xF1 or 0xF2 or 0xF3 or 0xF4 && w.Note > 0);
            list.Add(new SavedPatchEntry(
                ins.Name,
                ins.Ad,
                ins.Sr,
                ins.GateTimer,
                ins.FirstWave,
                ins.VibDelay,
                snap.Wavetable,
                ins.StPtr,
                usesSt ? stRows : null,
                ins.BaseProg,
                snap.Genome,
                snap.Filter));
        }
        string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    internal static (int Added, int SkippedDueToCap) DeserializeAndApplyInstrumentBank(string path)
    {
        string json = File.ReadAllText(path);
        var entries = JsonSerializer.Deserialize<List<SavedPatchEntry>>(json);
        if (entries is null || entries.Count == 0) return (0, 0);

        var currentSt = PreviewAudioService.GetCustomSpeedTable();
        bool stChanged = false;

        int EnsureStRow(byte l, byte r)
        {
            for (int i = 0; i < currentSt.Count; i++)
            {
                if (currentSt[i].L == l && currentSt[i].R == r)
                    return i + 1;
            }
            if (currentSt.Count >= Gt2Constants.MaxTableRows)
                return 0;
            currentSt.Add((l, r));
            stChanged = true;
            return currentSt.Count;
        }

        int added = 0;
        int skipped = 0;
        foreach (var e in entries)
        {
            if (PreviewAudioService.LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
            {
                skipped++;
                continue;
            }

            List<SidFontWtRow> wtSteps = e.WtSteps is { Count: > 0 } ? [.. e.WtSteps] : [];
            if (e.StRows is { Count: > 0 } srcSt && wtSteps.Count > 0)
            {
                for (int wi = 0; wi < wtSteps.Count; wi++)
                {
                    var row = wtSteps[wi];
                    if (row.Wave is 0xF1 or 0xF2 or 0xF3 or 0xF4 && row.Note >= 1 && row.Note <= srcSt.Count)
                    {
                        var stRow = srcSt[row.Note - 1];
                        int mapped = EnsureStRow(stRow.Wave, stRow.Note);
                        if (mapped > 0 && mapped != row.Note)
                            wtSteps[wi] = new SidFontWtRow(row.Wave, (byte)mapped);
                    }
                }
            }

            var created = PreviewAudioService.ImportInstrumentPatch(
                e.Name,
                e.Ad,
                e.Sr,
                e.GateTimer,
                e.FirstWave,
                e.VibDelay,
                wtSteps,
                e.Genome,
                e.Filter);
            if (created is null)
            {
                skipped++;
                continue;
            }

            bool updated = false;
            if (e.BaseProg is int bp)
            {
                created.BaseProg = bp;
                updated = true;
            }

            if (e.StPtr > 0)
            {
                if (e.StRows is { Count: > 0 } srcStForPtr && e.StPtr <= srcStForPtr.Count)
                {
                    var stRow = srcStForPtr[e.StPtr - 1];
                    int mapped = EnsureStRow(stRow.Wave, stRow.Note);
                    if (mapped > 0 && ((stRow.Wave & 0x80) == 0 || created.StPtr == 0 || created.StPtr != mapped))
                    {
                        created.StPtr = mapped;
                        updated = true;
                    }
                }
                else if (e.StPtr <= currentSt.Count && ((currentSt[e.StPtr - 1].L & 0x80) == 0 || created.StPtr == 0))
                {
                    created.StPtr = e.StPtr;
                    updated = true;
                }
            }

            if (updated)
                PreviewAudioService.MarkInstrumentCustomized(created);

            added++;
        }

        if (stChanged)
            PreviewAudioService.SetCustomSpeedTable(currentSt);

        return (added, skipped);
    }

    public void ExportInstrumentBank(string path) => SerializeInstrumentBank(path);

    public int ImportInstrumentBank(string path)
    {
        var before = _session.CaptureTrackerState(includeInstruments: true);
        var (added, skipped) = DeserializeAndApplyInstrumentBank(path);
        ShowAllInstruments = true;
        RebuildInstrumentCards();
        if (added > 0)
        {
            _session.MarkDirty();
            _preview.NotifySidInstrumentsRefreshed();
            var after = _session.CaptureTrackerState(includeInstruments: true);
            if (!_session.UndoHistory.IsRestoring)
            {
                _session.UndoHistory.Push(new DelegateUndoCommand(
                    "Import Instrument Bank",
                    undo: () => _session.RestoreTrackerState(before),
                    redo: () => _session.RestoreTrackerState(after)));
            }
        }
        if (skipped > 0)
            _session.NotifyStatus(Loc.Format("TrackerImportBankCapReached", added, Gt2Constants.MaxInstruments));
        return added;
    }

    public async Task<string> StreamCurrentToUltimate64Async()
    {
        string? host = ProjectSession.NullIfBlank(_session.Ultimate64Host);
        if (host is null)
            return Loc.Instance["TrackerU64NoHost"];
        if (!_session.HasActiveSong)
            return Loc.Instance["TrackerU64NoSong"];

        string tmpSng = Path.Combine(Path.GetTempPath(), $"m2s_u64_live_{Guid.NewGuid():N}.sng");
        try
        {
            var opts = _session.BuildPreviewOptions();
            opts.SngPath = tmpSng;
            var res = await Task.Run(() => new ConversionPipeline().Convert(opts, _ => { }));
            string target = !string.IsNullOrWhiteSpace(res.SidPath) && File.Exists(res.SidPath) ? res.SidPath : res.SngPath;
            if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
                return Loc.Instance["TrackerU64ExportFail"];
            await Ultimate64Client.PlaySidOrPrgAsync(host, target);
            return Loc.Format("TrackerU64Streamed", host);
        }
        catch (Exception ex)
        {
            return Loc.Format("TrackerU64Error", ex.Message);
        }
    }

    private static int FindDiatonicStep(int gt2Note, int scaleSteps, int pitchMask, int fallbackSemitones)
    {
        if (pitchMask == 0) return gt2Note + fallbackSemitones;
        int cur = gt2Note;
        int found = 0;
        for (int s = 1; s <= 12 && found < scaleSteps; s++)
        {
            cur = gt2Note + s;
            int pc = (cur - Gt2Constants.NoteMin) % 12;
            if ((pitchMask & (1 << pc)) != 0)
                found++;
        }
        return found == scaleSteps ? cur : gt2Note + fallbackSemitones;
    }

    // ───────────────────────────── Order-Matrix & Pattern Navigation ─────────────────────────────

    public void JumpToOrderEntry(int channel, TrackerOrderEntry entry, bool seekPlayback = true, bool enterSinglePattern = false)
    {
        if (Snapshot is null) return;
        SelectedChannel = Math.Clamp(channel, 0, Snapshot.TotalVoices - 1);
        SelectedRow = Math.Clamp(entry.StartRow, 0, Math.Max(0, Snapshot.TotalRows - 1));
        ApplyFocusedPattern(SelectedChannel, entry);
        OrderSlotFocused?.Invoke(SelectedChannel, entry.OrderIndex);
        if (enterSinglePattern)
            ViewMode = TrackerViewMode.SinglePattern;
        UpdateCellSummary();
        if (seekPlayback)
            _preview.Seek(Snapshot.TimeForRow(SelectedRow));
        VisualsChanged?.Invoke();
    }

    public void StepFocusedPattern(int delta)
    {
        if (Snapshot is not { } snap || SelectedChannel < 0 || SelectedChannel >= snap.ChannelOrders.Count) return;
        var list = snap.ChannelOrders[SelectedChannel];
        if (list.Count == 0) return;

        var cur = snap.FindOrderEntryAtRow(SelectedChannel, FocusedPatternStartRow);
        int idx = cur is not null ? cur.OrderIndex : 0;
        int nextIdx = Math.Clamp(idx + delta, 0, list.Count - 1);
        JumpToOrderEntry(SelectedChannel, list[nextIdx], seekPlayback: true, enterSinglePattern: false);
    }

    public void LoopFocusedPattern()
    {
        if (Snapshot is not { } snap || FocusedPatternLength <= 0) return;
        double startSec = snap.TimeForRow(FocusedPatternStartRow);
        double endSec = snap.TimeForRow(Math.Min(snap.TotalRows, FocusedPatternStartRow + FocusedPatternLength));
        if (endSec <= startSec) return;
        _preview.SetLoop(startSec, endSec);
        _preview.Seek(startSec);
        if (!_preview.IsPlaying)
            _preview.PlayAsync().FireAndForget(context: "Tracker");
    }

    public void ExitSinglePatternMode() => ViewMode = TrackerViewMode.Patterns;

    private void SyncFocusedPatternFromSelection()
    {
        if (Snapshot is not { } snap) return;
        var entry = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (entry is not null && SelectedRow >= entry.StartRow && SelectedRow < entry.EndRow)
        {
            ApplyFocusedPattern(SelectedChannel, entry);
        }
        else
        {
            FocusedPatternStartRow = Math.Max(0, (SelectedRow / snap.BarRows) * snap.BarRows);
            FocusedPatternLength = Math.Min(snap.BarRows, Math.Max(1, snap.TotalRows - FocusedPatternStartRow));
            FocusedPatternId = 0;
            FocusedPatternHeader = Loc.Format("TrackerFocusedBarHeader", snap.BarForRow(FocusedPatternStartRow), FocusedPatternLength);
        }
    }

    private void ApplyFocusedPattern(int channel, TrackerOrderEntry entry)
    {
        if (Snapshot is not { } snap) return;
        FocusedPatternStartRow = entry.StartRow;
        FocusedPatternLength = Math.Min(entry.PatternLength, Math.Max(1, snap.TotalRows - entry.StartRow));
        FocusedPatternId = entry.PatternId;

        var occ = snap.FindPatternOccurrences(entry.PatternId);
        string barPrefix = Loc.Instance["TrackerBarPrefix"];
        var bars = occ.Select(o => $"{barPrefix}{snap.BarForRow(o.Entry.StartRow)}").Distinct().Take(6).ToList();
        string barsList = bars.Count > 0 ? string.Join(", ", bars) + (occ.Count > 6 ? ", …" : "") : "";
        string tr = entry.Transpose != 0 ? $" · {Gt2Formatter.FormatTranspose(entry.Transpose)} st" : "";
        string rep = entry.RepeatCount > 1 ? $" · ×{entry.RepeatCount}" : "";
        int sharedChannels = occ.Select(o => o.Channel).Distinct().Count();
        string sharedSuffix = sharedChannels > 1 ? $" · {Loc.Format("TrackerPatternSharedFmt", sharedChannels)}" : "";
        FocusedPatternHeader = Loc.Format("TrackerFocusedPatternHeader",
            $"{entry.PatternId:X2}", channel + 1, FocusedPatternLength, rep, tr,
            snap.BarForRow(entry.StartRow), occ.Count, barsList) + sharedSuffix;
    }

    // ───────────────────────────── Order-Matrix Block Operations ─────────────────────────────

    private (int BlockStart, int BlockLen) GetCurrentBarBlockRange()
    {
        if (Snapshot is not { } snap) return (0, 16);
        int bl = Math.Max(1, snap.BarRows);
        int start = (Math.Clamp(SelectedRow, 0, Math.Max(0, snap.TotalRows - 1)) / bl) * bl;
        int len = Math.Min(bl, Math.Max(1, snap.TotalRows - start));
        return (start, len);
    }

    // ───────────────────────────── Mutable Orderlist & Pattern Lifecycle ─────────────────────────────

    private MutableArrangementData? GetActiveMutableArrangement()
        => _session.IsStandaloneMode ? _session.StandaloneSong?.Arrangement : _session.MutableArrangement;

    private void ApplyChannelPatternLengthToArrangement(int ch, int? targetLenNullable)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || Snapshot is not { } snap)
            return;
        if (ch < 0 || ch >= arr.ChannelOrders.Count || ch >= snap.ChannelRows.Length || snap.TotalRows <= 0)
            return;

        int targetLen = Math.Clamp(targetLenNullable ?? snap.BarRows, 1, Gt2Constants.MaxPatternRows);
        var cloned = arr.Clone();
        var col = snap.ChannelRows[ch];

        int oldLoopSlot = cloned.ChannelOrders[ch].LoopOrderIndex;
        int oldLoopRow = oldLoopSlot >= 0 && ch < snap.ChannelOrders.Count && oldLoopSlot < snap.ChannelOrders[ch].Count
            ? snap.ChannelOrders[ch][oldLoopSlot].StartRow
            : 0;

        var newChSlots = new List<MutableOrderSlot>();
        int newLoopSlot = 0;
        int newChTotalRows = 0;
        for (int start = 0; start < snap.TotalRows; start += targetLen)
        {
            int len = Math.Min(targetLen, snap.TotalRows - start);
            var chunk = new TrackerRow[len];
            Array.Copy(col, start, chunk, 0, len);

            int pid = -1;
            for (int p = 0; p < cloned.Patterns.Count; p++)
            {
                if (cloned.Patterns[p].RowCount != len) continue;
                var existing = cloned.Patterns[p].ToTrackerRows();
                bool match = true;
                for (int r = 0; r < len; r++)
                {
                    if (existing[r].Note != chunk[r].Note || existing[r].Inst != chunk[r].Inst
                        || existing[r].Cmd != chunk[r].Cmd || existing[r].Data != chunk[r].Data)
                    {
                        match = false;
                        break;
                    }
                }
                if (match) { pid = p; break; }
            }
            if (pid < 0)
            {
                pid = cloned.Patterns.Count;
                cloned.Patterns.Add(MutablePatternData.FromTrackerRows(chunk));
            }
            if (oldLoopRow >= start && oldLoopRow < start + len)
                newLoopSlot = newChSlots.Count;
            newChSlots.Add(new MutableOrderSlot { PatternId = pid, RepeatCount = 1, Transpose = 0 });
            newChTotalRows += len;
        }

        cloned.ChannelOrders[ch].Slots = newChSlots;
        cloned.ChannelOrders[ch].LoopOrderIndex = newChSlots.Count > 0
            ? Math.Clamp(newLoopSlot, 0, newChSlots.Count - 1)
            : 0;

        // Compact unused pattern IDs across all channels
        var usedIds = new SortedSet<int>();
        foreach (var ord in cloned.ChannelOrders)
            foreach (var sl in ord.Slots)
                if (sl.PatternId >= 0 && sl.PatternId < cloned.Patterns.Count)
                    usedIds.Add(sl.PatternId);
        var idMap = new Dictionary<int, int>(usedIds.Count);
        var compactedPats = new List<MutablePatternData>(usedIds.Count);
        foreach (int oldId in usedIds)
        {
            idMap[oldId] = compactedPats.Count;
            compactedPats.Add(cloned.Patterns[oldId]);
        }
        cloned.Patterns = compactedPats;
        foreach (var ord in cloned.ChannelOrders)
            foreach (var sl in ord.Slots)
                if (idMap.TryGetValue(sl.PatternId, out int mapped))
                    sl.PatternId = mapped;

        _session.TrackerBaselineArrangement = null;
        _pendingEditedCells.Clear();
        _session.TrackerOverrides.Clear();
        ResetBypassEditsQuietly();
        RebuildOverrideLookup();

        SetActiveMutableArrangement(cloned);
        RebuildSnapshotImmediate(cloned);
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
    }

    private void SetActiveMutableArrangement(MutableArrangementData? arr)
    {
        if (_session.IsStandaloneMode)
        {
            if (_session.StandaloneSong is not null)
                _session.StandaloneSong.Arrangement = arr;
        }
        else
        {
            _session.MutableArrangement = arr;
        }
    }

    public MutableArrangementData? EnsureMutableArrangement()
    {
        if (_session.IsStandaloneMode && _session.StandaloneSong is { } standalone)
        {
            if (standalone.Arrangement is { Patterns.Count: > 0 } existing)
                return existing;
            if (Snapshot is { Patterns.Count: > 0 } snap)
            {
                standalone.Arrangement = MutableArrangementData.FromPatternsAndOrders(
                    snap.Patterns, snap.ChannelOrders, snap.ChannelLoopOrderIndices);
                ReplayPendingOverridesToArrangement(snap);
                return standalone.Arrangement;
            }
            standalone.Arrangement = MutableArrangementData.CreateDefault(
                _session.NumSids * 3, standalone.Bars, standalone.BarRows);
            return standalone.Arrangement;
        }

        if (_session.MutableArrangement is { Patterns.Count: > 0 } existingMidi)
            return existingMidi;

        if (Snapshot is { Patterns.Count: > 0 } midiSnap)
        {
            _session.MutableArrangement = MutableArrangementData.FromPatternsAndOrders(
                midiSnap.Patterns, midiSnap.ChannelOrders, midiSnap.ChannelLoopOrderIndices);
            ReplayPendingOverridesToArrangement(midiSnap);
            return _session.MutableArrangement;
        }

        return null;
    }

    private void ReplayPendingOverridesToArrangement(PreviewTrackerSnapshot snap)
    {
        if (_session.TrackerOverrides.Count == 0)
            return;
        var editedCells = _session.TrackerOverrides
            .Select(o => (o.Channel, o.Row))
            .ToList();
        _session.ApplyEditedCellsToArrangementAndSnapshot(snap, editedCells);
    }

    public (int Channel, int SlotIndex) ResolveFocusedOrderSlot()
    {
        if (Snapshot is not { } snap || snap.TotalVoices <= 0)
            return (0, 0);
        int ch = Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1);
        var entry = snap.FindOrderEntryAtRow(ch, SelectedRow);
        if (entry is null)
            return (ch, 0);
        if (SelectedRow < entry.StartRow || SelectedRow >= entry.EndRow)
            return (ch, Math.Max(0, snap.ChannelOrders[ch].Count - 1));
        return (ch, entry.OrderIndex);
    }

    public void AssignOrderSlotPattern(int ch, int slotIdx, int patternId)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var slots = arr.ChannelOrders[ch].Slots;
        if (slotIdx < 0 || slotIdx >= slots.Count) return;
        if (patternId < 0) return;
        if (patternId >= Gt2Constants.MaxPatterns)
        {
            _session.NotifyStatus(patternId == arr.Patterns.Count
                ? Loc.Format("TrackerOrdPatternLimitNew", Gt2Constants.MaxPatterns)
                : Loc.Format("TrackerOrdInvalidPatternId", patternId, Gt2Constants.MaxPatterns));
            return;
        }

        if (patternId > arr.Patterns.Count)
        {
            _session.NotifyStatus(Loc.Format("TrackerOrdPatternMissing", patternId, arr.Patterns.Count, Gt2Constants.MaxPatterns));
            return;
        }

        PushUndoState();
        if (patternId == arr.Patterns.Count)
        {
            int curPid = slots[slotIdx].PatternId;
            int len = curPid >= 0 && curPid < arr.Patterns.Count
                ? Math.Clamp(arr.Patterns[curPid].RowCount, 1, Gt2Constants.MaxPatternRows)
                : (Snapshot?.BarRows ?? 16);
            var emptyRows = new TrackerRow[len];
            Array.Fill(emptyRows, TrackerRow.Empty);
            arr.Patterns.Add(MutablePatternData.FromTrackerRows(emptyRows));
        }

        slots[slotIdx].PatternId = patternId;
        CommitArrangementStructureEdit(ch, slotIdx, "Assign Pattern");
    }

    public void InsertOrderSlot(int ch, int slotIdx, bool clonePattern = false)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (chOrd.Slots.Count == 0) return;
        int clampedSlot = Math.Clamp(slotIdx, 0, chOrd.Slots.Count - 1);
        int curPid = chOrd.Slots[clampedSlot].PatternId;

        PushUndoState();
        bool hitPatternCap = arr.Patterns.Count >= Gt2Constants.MaxPatterns;
        int newPid;
        if (!hitPatternCap)
        {
            if (clonePattern && curPid >= 0 && curPid < arr.Patterns.Count)
            {
                newPid = arr.Patterns.Count;
                arr.Patterns.Add(arr.Patterns[curPid].Clone());
            }
            else
            {
                int len = curPid >= 0 && curPid < arr.Patterns.Count
                    ? Math.Clamp(arr.Patterns[curPid].RowCount, 1, Gt2Constants.MaxPatternRows)
                    : (Snapshot?.BarRows ?? 16);
                var emptyRows = new TrackerRow[len];
                Array.Fill(emptyRows, TrackerRow.Empty);
                newPid = arr.Patterns.Count;
                arr.Patterns.Add(MutablePatternData.FromTrackerRows(emptyRows));
            }
        }
        else
        {
            newPid = clonePattern ? curPid : 0;
        }

        int insertAt = clampedSlot + 1;
        chOrd.Slots.Insert(insertAt, new MutableOrderSlot { PatternId = newPid, RepeatCount = 1, Transpose = 0 });
        if (chOrd.LoopOrderIndex >= insertAt)
            chOrd.LoopOrderIndex = Math.Clamp(chOrd.LoopOrderIndex + 1, 0, chOrd.Slots.Count - 1);
        CommitArrangementStructureEdit(ch, insertAt, "Insert Order Slot");
        if (hitPatternCap)
            _session.NotifyStatus(Loc.Format("TrackerOrdPatternLimitNew", Gt2Constants.MaxPatterns));
    }

    public void DuplicateOrderSlot(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;

        PushUndoState();
        int insertAt = slotIdx + 1;
        chOrd.Slots.Insert(insertAt, chOrd.Slots[slotIdx].Clone());
        if (chOrd.LoopOrderIndex >= insertAt)
            chOrd.LoopOrderIndex = Math.Clamp(chOrd.LoopOrderIndex + 1, 0, chOrd.Slots.Count - 1);
        CommitArrangementStructureEdit(ch, insertAt);
    }

    public void DeleteOrderSlot(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (chOrd.Slots.Count <= 1 || slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;

        PushUndoState();
        chOrd.Slots.RemoveAt(slotIdx);
        if (chOrd.LoopOrderIndex > slotIdx)
            chOrd.LoopOrderIndex--;
        chOrd.LoopOrderIndex = Math.Clamp(chOrd.LoopOrderIndex, 0, chOrd.Slots.Count - 1);
        CommitArrangementStructureEdit(ch, Math.Min(slotIdx, chOrd.Slots.Count - 1));
    }

    public void MakeOrderSlotUnique(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;
        if (arr.Patterns.Count >= Gt2Constants.MaxPatterns)
        {
            _session.NotifyStatus(Loc.Format("TrackerOrdPatternLimitUnique", Gt2Constants.MaxPatterns));
            return;
        }

        int srcPid = chOrd.Slots[slotIdx].PatternId;
        if (srcPid < 0 || srcPid >= arr.Patterns.Count) return;

        PushUndoState();
        int newPid = arr.Patterns.Count;
        arr.Patterns.Add(arr.Patterns[srcPid].Clone());
        chOrd.Slots[slotIdx].PatternId = newPid;
        CommitArrangementStructureEdit(ch, slotIdx);
    }

    public void MoveOrderSlot(int ch, int slotIdx, int delta)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || delta == 0 || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        int targetIdx = slotIdx + delta;
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count || targetIdx < 0 || targetIdx >= chOrd.Slots.Count)
            return;

        PushUndoState();
        (chOrd.Slots[slotIdx], chOrd.Slots[targetIdx]) = (chOrd.Slots[targetIdx], chOrd.Slots[slotIdx]);
        if (chOrd.LoopOrderIndex == slotIdx)
            chOrd.LoopOrderIndex = targetIdx;
        else if (chOrd.LoopOrderIndex == targetIdx)
            chOrd.LoopOrderIndex = slotIdx;
        CommitArrangementStructureEdit(ch, targetIdx);
    }

    public void SetOrderSlotRepeat(int ch, int slotIdx, int repeat)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var slots = arr.ChannelOrders[ch].Slots;
        if (slotIdx < 0 || slotIdx >= slots.Count) return;
        int clamped = Math.Clamp(repeat, 1, 16);
        if (slots[slotIdx].RepeatCount == clamped) return;

        PushUndoState();
        slots[slotIdx].RepeatCount = clamped;
        CommitArrangementStructureEdit(ch, slotIdx);
    }

    public void SetOrderSlotTranspose(int ch, int slotIdx, int transpose)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var slots = arr.ChannelOrders[ch].Slots;
        if (slotIdx < 0 || slotIdx >= slots.Count) return;
        int clamped = Math.Clamp(transpose, -16, 14);
        if (slots[slotIdx].Transpose == clamped) return;

        PushUndoState();
        slots[slotIdx].Transpose = clamped;
        CommitArrangementStructureEdit(ch, slotIdx);
    }

    public void SetChannelLoopOrderIndex(int ch, int slotIdx)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        int clamped = Math.Clamp(slotIdx, 0, Math.Max(0, chOrd.Slots.Count - 1));
        if (chOrd.LoopOrderIndex == clamped) return;

        PushUndoState();
        chOrd.LoopOrderIndex = clamped;
        CommitArrangementStructureEdit(ch, clamped);
    }

    private bool TryResolveFocusedPatternForEdit(
        out MutableArrangementData arr,
        out int patternId,
        out int orderIndex,
        out List<TrackerRow> sourceRows,
        out int localRow)
    {
        arr = null!;
        patternId = -1;
        orderIndex = 0;
        sourceRows = null!;
        localRow = 0;

        if (EnsureMutableArrangement() is not { } mutable || Snapshot is not { } snap)
            return false;
        var entry = snap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (entry is not null && (SelectedRow < entry.StartRow || SelectedRow >= entry.EndRow))
            entry = null;
        int pid = entry?.PatternId ?? FocusedPatternId;
        if (pid < 0 || pid >= mutable.Patterns.Count)
            return false;

        var rows = mutable.GetPatternRows(pid);
        int len = rows.Count;
        if (len < 1)
            return false;

        arr = mutable;
        patternId = pid;
        orderIndex = entry?.OrderIndex ?? 0;
        sourceRows = rows;
        localRow = entry is not null
            ? (SelectedRow - entry.StartRow) % Math.Max(1, len)
            : Math.Clamp(SelectedRow - FocusedPatternStartRow, 0, Math.Max(0, len - 1));
        return true;
    }

    public void ResizeFocusedPattern(int newLen)
    {
        if (!TryResolveFocusedPatternForEdit(out var arr, out int pid, out int orderIndex, out _, out _))
            return;
        int clamped = Math.Clamp(newLen, 1, Gt2Constants.MaxPatternRows);
        if (arr.Patterns[pid].RowCount == clamped) return;

        PushUndoState();
        arr.ResizePattern(pid, clamped);
        CommitArrangementStructureEdit(SelectedChannel, orderIndex);
    }

    public bool ExpandCurrentPattern()
    {
        if (!TryResolveFocusedPatternForEdit(out var arr, out int pid, out int orderIndex, out var srcRows, out int localRow))
            return false;

        int oldLen = srcRows.Count;
        int newLen = oldLen * 2;
        if (newLen > Gt2Constants.MaxPatternRows)
            return false;

        var expanded = new List<TrackerRow>(newLen);
        for (int r = 0; r < oldLen; r++)
        {
            var evenRow = srcRows[r];
            var oddRow = TrackerRow.Empty;
            if (evenRow.Cmd == Gt2Constants.CmdNoteDelay && evenRow.Data >= 2 && evenRow.Note != Gt2Constants.NoteRest)
            {
                oddRow = new TrackerRow
                {
                    Note = evenRow.Note,
                    Inst = evenRow.Inst,
                    Cmd = 0,
                    Data = 0,
                };
                evenRow = TrackerRow.Empty;
            }
            expanded.Add(evenRow);
            expanded.Add(oddRow);
        }

        PushUndoState();
        arr.Patterns[pid] = MutablePatternData.FromTrackerRows(expanded);
        CommitArrangementStructureEdit(SelectedChannel, orderIndex, "Expand Pattern ×2", mappedLocalRow: localRow * 2);
        return true;
    }

    public bool ShrinkCurrentPattern()
    {
        if (!TryResolveFocusedPatternForEdit(out var arr, out int pid, out int orderIndex, out var srcRows, out int localRow))
            return false;

        int oldLen = srcRows.Count;
        if (oldLen < 8 || (oldLen % 2) != 0)
            return false;
        int newLen = oldLen / 2;

        var shrunk = new List<TrackerRow>(newLen);
        for (int k = 0; k < newLen; k++)
        {
            var evenRow = srcRows[2 * k];
            var oddRow = srcRows[2 * k + 1];
            if (evenRow.Note == Gt2Constants.NoteRest && oddRow.Note != Gt2Constants.NoteRest)
            {
                evenRow.Note = oddRow.Note;
                evenRow.Inst = oddRow.Inst;
                if (evenRow.Cmd == 0 && evenRow.Data == 0)
                {
                    evenRow.Cmd = Gt2Constants.CmdNoteDelay;
                    evenRow.Data = 0x03;
                }
            }
            shrunk.Add(evenRow);
        }

        PushUndoState();
        arr.Patterns[pid] = MutablePatternData.FromTrackerRows(shrunk);
        CommitArrangementStructureEdit(SelectedChannel, orderIndex, "Shrink Pattern ÷2", mappedLocalRow: localRow / 2);
        return true;
    }

    private void RestoreMappedLocalRow(int mappedLocalRow)
    {
        if (Snapshot is not { } updatedSnap) return;
        var newEntry = updatedSnap.FindOrderEntryAtRow(SelectedChannel, SelectedRow);
        if (newEntry is not null && newEntry.EndRow > newEntry.StartRow)
        {
            SelectedRow = Math.Clamp(newEntry.StartRow + mappedLocalRow, newEntry.StartRow, newEntry.EndRow - 1);
            SyncFocusedPatternFromSelection();
            UpdateCellSummary();
            VisualsChanged?.Invoke();
        }
    }

    public void ExecuteOrderContextAction(int ch, int slotIdx, OrderContextAction action)
    {
        var arr = EnsureMutableArrangement();
        if (arr is null || ch < 0 || ch >= arr.ChannelOrders.Count) return;
        var chOrd = arr.ChannelOrders[ch];
        if (slotIdx < 0 || slotIdx >= chOrd.Slots.Count) return;
        var slot = chOrd.Slots[slotIdx];

        switch (action)
        {
            case OrderContextAction.NewEmpty:
                AssignOrderSlotPattern(ch, slotIdx, arr.Patterns.Count);
                break;
            case OrderContextAction.MakeUnique:
                MakeOrderSlotUnique(ch, slotIdx);
                break;
            case OrderContextAction.InsertSlot:
                InsertOrderSlot(ch, slotIdx, clonePattern: false);
                break;
            case OrderContextAction.DuplicateSlot:
                DuplicateOrderSlot(ch, slotIdx);
                break;
            case OrderContextAction.DeleteSlot:
                DeleteOrderSlot(ch, slotIdx);
                break;
            case OrderContextAction.RepeatIncrement:
                SetOrderSlotRepeat(ch, slotIdx, slot.RepeatCount + 1);
                break;
            case OrderContextAction.RepeatDecrement:
                SetOrderSlotRepeat(ch, slotIdx, slot.RepeatCount - 1);
                break;
            case OrderContextAction.TransposeIncrement:
                SetOrderSlotTranspose(ch, slotIdx, slot.Transpose + 1);
                break;
            case OrderContextAction.TransposeDecrement:
                SetOrderSlotTranspose(ch, slotIdx, slot.Transpose - 1);
                break;
            case OrderContextAction.TransposeReset:
                SetOrderSlotTranspose(ch, slotIdx, 0);
                break;
            case OrderContextAction.SetLoop:
                SetChannelLoopOrderIndex(ch, slotIdx);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    public async Task OptimizeAndDeduplicatePatternsAsync()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;

        int expectedSubtune = _session.ActiveSubtuneIndex;
        bool expectedStandalone = _session.IsStandaloneMode;
        var expectedSong = _session.StandaloneSong;
        string expectedInput = _session.InputPath;

        var activeArr = GetActiveMutableArrangement();
        var prevLoopRows = new int?[snap.TotalVoices];
        for (int c = 0; c < snap.TotalVoices && c < snap.ChannelOrders.Count; c++)
        {
            int oldLoopSlot = activeArr is not null && c < activeArr.ChannelOrders.Count
                ? activeArr.ChannelOrders[c].LoopOrderIndex
                : (c < snap.ChannelLoopOrderIndices.Count ? snap.ChannelLoopOrderIndices[c] : 0);
            if (oldLoopSlot > 0 && oldLoopSlot < snap.ChannelOrders[c].Count)
                prevLoopRows[c] = snap.ChannelOrders[c][oldLoopSlot].StartRow;
        }

        var beforeArr = activeArr?.Clone()
            ?? MutableArrangementData.FromPatternsAndOrders(snap.Patterns, snap.ChannelOrders, snap.ChannelLoopOrderIndices);
        var before = _session.CaptureTrackerState() with { Arrangement = beforeArr };

        var chRowsList = snap.ChannelRows.Select(c => c.ToList()).ToList();
        var instruments = snap.Instruments.ToList();
        var tables = snap.Tables;
        int? overridePlen = _session.BuildPreviewOptions().PatternLen;
        int?[]? chPatLens = _session.SnapshotChannelPatternLens();

        var (patterns, chOrders, _, _) = await Task.Run(() =>
            PatternOptimizer.OptimizePatternsAndOrderlists(
                chRowsList, snap.TotalRows, overridePlen, instruments, tables, chPatLens));

        if (_disposed
            || !ReferenceEquals(Snapshot, snap)
            || _session.ActiveSubtuneIndex != expectedSubtune
            || _session.IsStandaloneMode != expectedStandalone
            || !ReferenceEquals(_session.StandaloneSong, expectedSong)
            || !string.Equals(_session.InputPath, expectedInput, StringComparison.Ordinal))
        {
            return;
        }

        var patRo = patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
        var decodedOrders = new List<IReadOnlyList<TrackerOrderEntry>>(chOrders.Count);
        var loopIndices = new List<int>(chOrders.Count);
        for (int c = 0; c < chOrders.Count; c++)
        {
            var (entries, loopIdx) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(chOrders[c], patRo);
            if (c < prevLoopRows.Length && prevLoopRows[c] is int loopRow && entries.Count > 0)
            {
                int mapped = entries.Count - 1;
                for (int s = 0; s < entries.Count; s++)
                {
                    if ((entries[s].StartRow <= loopRow && loopRow < entries[s].EndRow) || entries[s].StartRow >= loopRow)
                    {
                        mapped = s;
                        break;
                    }
                }
                loopIdx = mapped;
            }
            decodedOrders.Add(entries);
            loopIndices.Add(loopIdx);
        }

        var optimizedArr = MutableArrangementData.FromPatternsAndOrders(patRo, decodedOrders, loopIndices);
        SetActiveMutableArrangement(optimizedArr);
        var (ch, slotIdx) = ResolveFocusedOrderSlot();
        CommitArrangementStructureEdit(ch, slotIdx, undoLabel: null);
        if (!_session.UndoHistory.IsRestoring)
        {
            var after = _session.CaptureTrackerState();
            _session.UndoHistory.Push(new DelegateUndoCommand(
                "Optimize Patterns",
                undo: () => _session.RestoreTrackerState(before),
                redo: () => _session.RestoreTrackerState(after)));
        }
    }

    private void CommitArrangementStructureEdit(int focusCh, int focusSlotIdx, string? undoLabel = "Orderlist Edit", int? mappedLocalRow = null)
    {
        var arr = GetActiveMutableArrangement();
        if (arr is null)
        {
            DiscardPendingUndo();
            return;
        }

        _session.TrackerBaselineArrangement = null;
        _pendingEditedCells.Clear();
        _session.TrackerOverrides.Clear();
        ResetBypassEditsQuietly();
        RebuildOverrideLookup();

        RebuildSnapshotImmediate(arr);
        if (Snapshot is { } snap)
        {
            if (_session.StandaloneSong is { } spec)
                spec.Bars = Math.Clamp((int)Math.Ceiling(snap.TotalRows / (double)Math.Max(1, snap.BarRows)), 1, 256);

            int ch = Math.Clamp(focusCh, 0, Math.Max(0, snap.TotalVoices - 1));
            SelectedChannel = ch;
            if (ch < snap.ChannelOrders.Count && snap.ChannelOrders[ch].Count > 0)
            {
                int slot = Math.Clamp(focusSlotIdx, 0, snap.ChannelOrders[ch].Count - 1);
                var entry = snap.ChannelOrders[ch][slot];
                SelectedRow = Math.Clamp(entry.StartRow, 0, Math.Max(0, snap.TotalRows - 1));
                ApplyFocusedPattern(ch, entry);
                OrderSlotFocused?.Invoke(ch, slot);
            }
            if (mappedLocalRow is int mapped)
                RestoreMappedLocalRow(mapped);
            else
                UpdateCellSummary();
        }

        _session.MarkDirty();
        _session.NotifyTrackerOverridesChanged();
        VisualsChanged?.Invoke();
        if (undoLabel is not null)
            CommitPendingUndo(undoLabel);
        else
            DiscardPendingUndo();
    }

    private void RebuildSnapshotImmediate(MutableArrangementData arr, TrackerRow[][]? preExpandedRows = null, int? preTotalRows = null)
    {
        var oldSnap = Snapshot;
        int numSids = oldSnap?.NumSids ?? _session.NumSids;
        int voices = numSids * 3;
        TrackerRow[][] chRows;
        int totalRows;
        if (preExpandedRows is not null && preTotalRows.HasValue)
        {
            chRows = preExpandedRows;
            totalRows = Math.Max(1, preTotalRows.Value);
        }
        else
        {
            chRows = arr.ExpandToChannelRows(voices, out totalRows);
            totalRows = Math.Max(1, totalRows);
            if (!_session.BypassTrackerEdits && _session.TrackerOverrides.Count > 0)
                TrackerCellOverride.ApplyTo(chRows, _session.TrackerOverrides);
        }

        int barRows = oldSnap?.BarRows ?? (_session.StandaloneSong?.BarRows ?? 16);
        int beatRows = oldSnap?.BeatRows ?? Math.Clamp(_session.StandaloneSong?.RowsPerBeat ?? 4, 2, 8);
        int tsNum = _session.IsStandaloneMode && _session.StandaloneSong is { } stSpecMeter ? stSpecMeter.TsNum : (oldSnap?.TsNum ?? 4);
        int tsDen = _session.IsStandaloneMode && _session.StandaloneSong is { } stSpecDen ? stSpecDen.TsDen : (oldSnap?.TsDen ?? 4);
        double secPerRow = _session.IsStandaloneMode && _session.StandaloneSong is { } stSpecBpm
            ? stSpecBpm.SecPerRow
            : (oldSnap?.SecPerRow ?? 0.125);
        var instruments = PreviewAudioService.LastSidInstruments.Count > 0
            ? PreviewAudioService.LastSidInstruments.ToList()
            : (oldSnap?.Instruments.ToList() ?? []);
        var tables = oldSnap?.Tables ?? new SongTables();
        var chipModels = oldSnap?.ChipModels ?? Enumerable.Repeat(_session.Is6581 ? SidChipModel.Mos6581 : SidChipModel.Mos8580, numSids).ToArray();

        int ms = _session.Multispeed;
        double frameHz = _session.VideoStandardIndex == 1 ? 60.0 : 50.0;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int fallbackTicks = Math.Clamp((int)Math.Round(secPerRow * tickHz), 2, 127);
        double[] rowTimes = SngReader.ComputeRowTimestamps(chRows, tables, totalRows, tickHz, fallbackTicks);
        double totalDurSec = rowTimes.Length > totalRows ? rowTimes[totalRows] : totalRows * secPerRow;
        double avgSecPerRow = totalRows > 0 && totalDurSec > 0 ? totalDurSec / totalRows : secPerRow;

        int stropheCount = oldSnap?.StropheCount ?? 1;
        int stropheStride = stropheCount > 1 ? Math.Max(1, totalRows / stropheCount) : totalRows;

        var newSnap = PreviewTrackerSnapshot.BuildFromArrangement(
            arr, chRows, totalRows, avgSecPerRow, barRows, beatRows, stropheStride, stropheCount,
            tsNum, tsDen, numSids, chipModels, instruments, tables, rowTimes);

        PreviewAudioService.SetTrackerSnapshot(newSnap);
        if (newSnap.TotalRows > 0)
            PreviewAudioService.RebuildPreviewTimelineFromSnapshot(newSnap);
        Snapshot = newSnap;
        HasSnapshot = newSnap.TotalRows > 0;
        var models = string.Join("/", newSnap.ChipModels.Select(m => m == SidChipModel.Mos6581 ? "6581" : "8580"));
        StatsText = $"{newSnap.NumSids}× SID ({models}) · {newSnap.TotalVoices}V · {newSnap.Patterns.Count} Patterns · {newSnap.ReusePct:F0}% Dedup · {newSnap.TsNum}/{newSnap.TsDen}";
        SelectedRow = Math.Clamp(SelectedRow, 0, Math.Max(0, newSnap.TotalRows - 1));
        SelectedChannel = Math.Clamp(SelectedChannel, 0, Math.Max(0, newSnap.TotalVoices - 1));
        UpdateBudgetMetrics(newSnap);
        SyncFocusedPatternFromSelection();
        UpdateCellSummary();
    }

    // ───────────────────────────── C64 Budget, Raster & Register Metrics ─────────────────────────────

    private void UpdateBudgetMetrics(PreviewTrackerSnapshot snap)
    {
        int? maxRam = int.TryParse(_session.MaxRamBytesText?.Trim(), out int parsedRam) && parsedRam > 0 ? parsedRam : null;
        var m = snap.ComputeBudgetMetrics(maxRam);

        RamUsageText = $"{m.EstimatedTotalRamBytes / 1024.0:F1} / {m.TargetRamBytes / 1024.0:F1} KB";
        RamProgressPct = Math.Clamp(m.RamRatio * 100.0, 0.0, 100.0);
        RamStatusBrush = BrushForRatio(m.RamRatio);
        RamTooltip = Loc.Format("TrackerRamTooltip",
            $"{m.EstimatedTotalRamBytes:N0}",
            $"{m.TargetRamBytes:N0}",
            snap.NumSids,
            $"{m.PlayerOverheadBytes:N0}",
            m.PatternCount,
            $"{m.PackedPatternBytes:N0}",
            snap.TotalVoices,
            $"{m.OrderTotalBytes:N0}",
            m.OrderPeakChannelBytes,
            m.ActiveInstrumentCount,
            $"{(m.ActiveInstrumentCount * 9) + ((m.WtRows + m.PtRows + m.FtRows + m.StRows) * 2):N0}");

        PatternsBudgetText = $"{m.PatternCount}/{m.MaxPatterns} ({snap.ReusePct:F0}% Dedup)";
        PatternsStatusBrush = BrushForRatio(m.PatternRatio);
        InstBudgetText = $"{m.ActiveInstrumentCount}/{m.MaxInstruments}";
        InstStatusBrush = m.ActiveInstrumentCount > m.MaxInstruments
            ? StatusRedBrush
            : (m.ActiveInstrumentCount >= 54 ? StatusAmberBrush : StatusNeutralBrush);
        TablesBudgetText = $"WT {m.WtRows} · PT {m.PtRows} · FT {m.FtRows} · ST {m.StRows} / {m.MaxTableRows}";
        int peakTableRows = Math.Max(Math.Max(m.WtRows, m.PtRows), Math.Max(m.FtRows, m.StRows));
        TablesStatusBrush = peakTableRows >= m.MaxTableRows
            ? StatusRedBrush
            : (peakTableRows >= 220 ? StatusAmberBrush : StatusNeutralBrush);
        OrderPeakText = $"{m.OrderPeakChannelBytes}/{m.MaxOrderBytes} B";
        OrderStatusBrush = BrushForRatio(m.OrderPeakRatio);

        var r = snap.EstimateRasterTime(_session.Multispeed, _session.VideoStandardIndex == 1);
        RasterBudgetText = Loc.Format("TrackerRasterBudgetFmt", r.EstimatedLines, r.FrameLines, $"{r.CpuPct:F0}");
        RasterStatusBrush = r.CpuPct switch
        {
            > 70.0 => StatusRedBrush,
            >= 40.0 => StatusAmberBrush,
            _ => StatusGreenBrush,
        };
    }

    private static IBrush BrushForRatio(double ratio) => ratio switch
    {
        > 1.0 => StatusRedBrush,     // red (over limit)
        >= 0.80 => StatusAmberBrush, // amber (warning)
        _ => StatusGreenBrush,       // emerald (healthy)
    };

    public void UpdateLiveRegisterStrip(int refRow) => UpdateLiveRegisters(refRow);

    public void UpdateLiveRegisters(int refRow)
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices)
        {
            LiveRegisterStrip = "";
            return;
        }

        int selChip = SelectedChannel / 3;
        int selVoiceInChip = SelectedChannel % 3;
        Span<byte> selChipRegs = stackalloc byte[25];
        bool isPlaying = _preview.IsPlaying;
        long? pausedFrame = null;
        if (!isPlaying && _preview.IsSidPreview)
        {
            var status = PreviewAudioService.GetStatus();
            if (status.TotalFrames > 0 && status.SampleRate > 0)
            {
                long frameIdx = (long)Math.Round(snap.TimeForRow(refRow) * status.SampleRate);
                pausedFrame = Math.Clamp(frameIdx, 0L, (long)status.TotalFrames - 1);
            }
        }
        bool hasLiveSelChip = isPlaying
            ? PreviewAudioService.TryGetChipRegisters(selChip, selChipRegs)
            : (pausedFrame is { } pfSel && PreviewAudioService.TryGetChipRegistersAt(pfSel, selChip, selChipRegs));

        var summary = snap.GetVoiceRegisterSummaryAt(SelectedChannel, refRow);
        ushort selChipBase = SidRegisterFormatter.ParseChipBaseAddress(selChip, _session.Sid2Address);
        int regBase = selChipBase + selVoiceInChip * 7;

        if (hasLiveSelChip)
        {
            int vo = selVoiceInChip * 7;
            ushort freq = (ushort)(selChipRegs[vo] | (selChipRegs[vo + 1] << 8));
            byte ctrl = selChipRegs[vo + 4];
            byte ad = selChipRegs[vo + 5];
            byte sr = selChipRegs[vo + 6];
            string waveTxt = Gt2Formatter.FormatWaveShort((byte)(ctrl & 0xFE));
            if ((ctrl & 0x01) != 0)
                waveTxt = waveTxt == "—" ? "GATE" : $"{waveTxt}+GATE";
            byte resFilt = selChipRegs[23];
            byte modeVol = selChipRegs[24];
            string fTag = (resFilt & (1 << selVoiceInChip)) != 0
                ? $"{SidRegisterFormatter.FormatFilterModeWith3Off(modeVol)} ${selChipRegs[22]:X2}"
                : "OFF";
            LiveRegisterStrip = $"${regBase:X4} · V{SelectedChannel + 1} · {summary.NoteText} · FREQ ${freq:X4} · WAVE {waveTxt} · AD {ad:X2} · SR {sr:X2} · FLT {fTag}";
        }
        else
        {
            string waveTxt = Gt2Formatter.FormatWaveShort(summary.WaveBits);
            if (summary.GateOn)
                waveTxt = waveTxt == "—" ? "GATE" : $"{waveTxt}+GATE";
            LiveRegisterStrip = $"${regBase:X4} · V{summary.Channel + 1} · {summary.NoteText} · WAVE {waveTxt} · AD {summary.Ad:X2} · SR {summary.Sr:X2} · FLT {summary.FilterTag}";
        }

        if (!ShowRegisterInspector)
            return;

        int inspChip = Math.Clamp(InspectorChipIndex, 0, Math.Max(0, snap.NumSids - 1));
        Span<byte> inspRegs = stackalloc byte[25];
        if (inspChip == selChip && hasLiveSelChip)
        {
            ApplyChipRegisters(inspChip, selChipRegs, isLive: true);
        }
        else if (isPlaying && PreviewAudioService.TryGetChipRegisters(inspChip, inspRegs))
        {
            ApplyChipRegisters(inspChip, inspRegs, isLive: true);
        }
        else if (!isPlaying && pausedFrame is { } pfInsp && PreviewAudioService.TryGetChipRegistersAt(pfInsp, inspChip, inspRegs))
        {
            ApplyChipRegisters(inspChip, inspRegs, isLive: true);
        }
        else
        {
            BuildStaticChipRegisterSnapshot(snap, inspChip, refRow, inspRegs);
            ApplyChipRegisters(inspChip, inspRegs, isLive: false);
        }
    }

    /// <summary>Populates the structured $D400–$D418 Register Inspector fields from a 25-byte chip register block.</summary>
    public void ApplyChipRegisters(int chipIdx, ReadOnlySpan<byte> regs, bool isLive = true)
    {
        if (regs.Length < 25)
            return;

        int c = Math.Clamp(chipIdx, 0, 2);
        if (InspectorChipIndex != c)
        {
            _suppressInspectorChipRefresh = true;
            try { InspectorChipIndex = c; }
            finally { _suppressInspectorChipRefresh = false; }
        }
        InspectorChipAddr = SidRegisterFormatter.FormatChipBaseAddress(c, _session.Sid2Address);
        ushort baseAddr = SidRegisterFormatter.ParseChipBaseAddress(c, _session.Sid2Address);
        IsInspectorLive = isLive;
        InspectorSourceTag = isLive ? "LIVE" : "SNAP";

        for (int v = 0; v < 3; v++)
        {
            int o = v * 7;
            byte fLo = regs[o];
            byte fHi = regs[o + 1];
            ushort freq = (ushort)(fLo | (fHi << 8));
            byte pwLo = regs[o + 2];
            byte pwHi = regs[o + 3];
            ushort pw12 = (ushort)((pwLo | (pwHi << 8)) & 0x0FFF);
            byte ctrl = regs[o + 4];
            byte ad = regs[o + 5];
            byte sr = regs[o + 6];

            int rStart = baseAddr + o;
            var vm = InspectorVoices[v];
            vm.VoiceHeader = $"V{v + 1} · ${rStart:X4}–${rStart + 6:X4}";
            vm.FreqLoHex = $"${fLo:X2}";
            vm.FreqHiHex = $"${fHi:X2}";
            vm.FreqWordHex = $"${freq:X4}";
            vm.PwLoHex = $"${pwLo:X2}";
            vm.PwHiHex = $"${pwHi:X2}";
            vm.Pw12Hex = $"${pw12:X3}";
            vm.CtrlHex = $"${ctrl:X2}";
            vm.CtrlFlags = SidRegisterFormatter.FormatCtrlFlags(ctrl);
            vm.AdHex = $"${ad:X2}";
            vm.SrHex = $"${sr:X2}";
            vm.GateOn = (ctrl & 0x01) != 0;
        }

        byte cutLo = (byte)(regs[21] & 0x07);
        byte cutHi = regs[22];
        ushort cut11 = (ushort)(cutLo | (cutHi << 3));
        byte resFilt = regs[23];
        byte res = (byte)((resFilt >> 4) & 0x0F);
        byte modeVol = regs[24];
        byte vol = (byte)(modeVol & 0x0F);

        InspectorCutLoHex = $"${cutLo:X2}";
        InspectorCutHiHex = $"${cutHi:X2}";
        InspectorCut11Text = $"${cut11:X3}";
        InspectorResFiltHex = $"${resFilt:X2}";
        InspectorResText = $"{res:X1}";
        InspectorFiltVoicesText = SidRegisterFormatter.FormatFilterVoiceMask(resFilt);
        InspectorModeVolHex = $"${modeVol:X2}";
        InspectorFilterModeText = SidRegisterFormatter.FormatFilterModeWith3Off(modeVol);
        InspectorMasterVolText = $"${vol:X1}";
    }

    private static void BuildStaticChipRegisterSnapshot(PreviewTrackerSnapshot snap, int chipIdx, int refRow, Span<byte> dest)
    {
        dest.Clear();
        int clampedRow = Math.Clamp(refRow, 0, Math.Max(0, snap.TotalRows - 1));
        for (int v = 0; v < 3; v++)
        {
            int ch = chipIdx * 3 + v;
            if (ch >= snap.TotalVoices) continue;
            var vs = snap.GetVoiceRegisterSummaryAt(ch, clampedRow);
            int o = v * 7;
            byte ctrl = vs.WaveBits;
            if (vs.GateOn) ctrl |= 0x01;
            dest[o + 4] = ctrl;
            dest[o + 5] = vs.Ad;
            dest[o + 6] = vs.Sr;
        }
        var flt = snap.GetChipFilterStateAt(chipIdx, clampedRow);
        var (vol, _) = snap.GetChipMasterVolAt(chipIdx, clampedRow);
        byte modeByte = 0;
        if (flt.FilterPtr > 0)
        {
            if (flt.Mode.Contains("LP", StringComparison.OrdinalIgnoreCase)) modeByte |= 0x10;
            if (flt.Mode.Contains("BP", StringComparison.OrdinalIgnoreCase)) modeByte |= 0x20;
            if (flt.Mode.Contains("HP", StringComparison.OrdinalIgnoreCase)) modeByte |= 0x40;
            dest[22] = flt.Cutoff;
            dest[23] = (byte)(((flt.Resonance & 0x0F) << 4) | (flt.FilteredVoiceMask & 0x07));
        }
        dest[24] = (byte)(modeByte | (vol & 0x0F));
    }

    // ───────────────────────────── Row-Audition (Alt+Space) ─────────────────────────────

    public void AuditionCurrentRowChord()
    {
        if (Snapshot is not { } snap || SelectedRow < 0 || SelectedRow >= snap.TotalRows)
            return;

        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var cell = snap.ChannelRows[ch][SelectedRow];
            if (cell.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax)
                continue;

            int instId = cell.Inst;
            if (instId <= 0)
            {
                var col = snap.ChannelRows[ch];
                for (int r = SelectedRow - 1; r >= 0; r--)
                {
                    if (col[r].Inst > 0) { instId = col[r].Inst; break; }
                }
            }
            if (instId <= 0)
                instId = FocusedInstrumentId > 0 ? FocusedInstrumentId : 1;

            if (snap.FindInstrument(instId) is { } ins)
            {
                int midiPitch = Math.Clamp((cell.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                PreviewAudioService.AuditionSidInstrument(ins, midiPitch, _session.Is6581, _session.Multispeed, 0.30f);
            }
        }
    }

    // ───────────────────────────── Command Palette (Ctrl+K) ─────────────────────────────

    private static TrackerCommandItem[] AllCommands =>
    [
        new("new_song", Loc.Instance["TrackerCmdNewSong"], "", Loc.Instance["TrackerCmdCatFile"]),
        new("import_sng", Loc.Instance["TrackerCmdImportSng"], "", Loc.Instance["TrackerCmdCatFile"]),
        new("export_mid", Loc.Instance["TrackerCmdExportMid"], "", Loc.Instance["TrackerCmdCatFile"]),
        new("add_subtune", Loc.Instance["TrackerCmdAddSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("rename_subtune", Loc.Instance["TrackerCmdRenameSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("clone_subtune", Loc.Instance["TrackerCmdCloneSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("delete_subtune", Loc.Instance["TrackerCmdDeleteSubtune"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("move_subtune_up", Loc.Instance["TrackerCmdMoveSubtuneUp"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("move_subtune_down", Loc.Instance["TrackerCmdMoveSubtuneDown"], "", Loc.Instance["TrackerCmdCatSubtunes"]),
        new("toggle_edit", Loc.Instance["TrackerCmdToggleEdit"], "Space", Loc.Instance["TrackerCmdCatEditor"]),
        new("toggle_wide", Loc.Instance["TrackerCmdToggleWide"], "", Loc.Instance["TrackerCmdCatView"]),
        new("play_from_start", Loc.Instance["TrackerCmdPlayFromStart"], "Ctrl+F5", Loc.Instance["TrackerCmdCatPlayback"]),
        new("loop_pattern", Loc.Instance["TrackerCmdLoopPattern"], "Ctrl+L", Loc.Instance["TrackerCmdCatPlayback"]),
        new("panic", Loc.Instance["TrackerCmdPanic"], "Shift+Esc", Loc.Instance["TrackerCmdCatPlayback"]),
        new("mute_voice", Loc.Instance["TrackerCmdMuteVoice"], "F9", Loc.Instance["TrackerCmdCatPlayback"]),
        new("solo_voice", Loc.Instance["TrackerCmdSoloVoice"], "F10", Loc.Instance["TrackerCmdCatPlayback"]),
        new("audition_row", Loc.Instance["TrackerCmdAuditionRow"], "Alt+Space", Loc.Instance["TrackerCmdCatPlayback"]),
        new("pack_arp", Loc.Instance["TrackerCmdPackArp"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("triad", Loc.Instance["TrackerCmdTriad"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("bordun", Loc.Instance["TrackerCmdBordun"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("humanize", Loc.Instance["TrackerCmdHumanize"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("legato", Loc.Instance["TrackerCmdLegato"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("swing", Loc.Instance["TrackerCmdSwing"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("interp_fx", Loc.Instance["TrackerCmdInterpFx"], "Ctrl+I", Loc.Instance["TrackerCmdCatEditor"]),
        new("select_all", Loc.Instance["TrackerCmdSelectAll"], "Ctrl+A", Loc.Instance["TrackerCmdCatEditor"]),
        new("mix_paste", Loc.Instance["TrackerCmdMixPaste"], "Ctrl+Shift+V", Loc.Instance["TrackerCmdCatEditor"]),
        new("flood_selection", Loc.Instance["TrackerCmdFloodSelection"], "Ctrl+F", Loc.Instance["TrackerCmdCatEditor"]),
        new("insert_row_all", Loc.Instance["TrackerCmdInsertRowAll"], "Ctrl+Ins", Loc.Instance["TrackerCmdCatEditor"]),
        new("delete_row_all", Loc.Instance["TrackerCmdDeleteRowAll"], "Ctrl+Shift+Back", Loc.Instance["TrackerCmdCatEditor"]),
        new("expand_pattern", Loc.Instance["TrackerCmdExpandPattern"], "Ctrl+Shift+E", Loc.Instance["TrackerCmdCatEditor"]),
        new("shrink_pattern", Loc.Instance["TrackerCmdShrinkPattern"], "Ctrl+Shift+D", Loc.Instance["TrackerCmdCatEditor"]),
        new("apply_inst_selection", Loc.Instance["TrackerCmdApplyInstSelection"], "Ctrl+Click", Loc.Instance["TrackerCmdCatEditor"]),
        new("toggle_drums", Loc.Instance["TrackerCmdToggleDrums"], "", Loc.Instance["TrackerCmdCatTools"]),
        new("toggle_regs", Loc.Instance["TrackerCmdToggleRegs"], "", Loc.Instance["TrackerCmdCatView"]),
        new("find_replace", Loc.Instance["TrackerCmdFindReplace"], "Ctrl+H", Loc.Instance["TrackerCmdCatTools"]),
        new("next_conflict", Loc.Instance["TrackerCmdNextConflict"], "", Loc.Instance["TrackerCmdCatDiag"]),
        new("optimize_patterns", Loc.Instance["TrackerOptimizePatterns"], "", Loc.Instance["TrackerCmdCatTools"]),
        new("stream_u64", Loc.Instance["TrackerCmdStreamU64"], "", Loc.Instance["TrackerCmdCatHardware"]),
        new("bypass_edits", Loc.Instance["TrackerCmdBypassEdits"], "", Loc.Instance["TrackerCmdCatEditor"]),
        new("capture_notes", Loc.Instance["TrackerCmdCaptureNotes"], "", Loc.Instance["TrackerCmdCatEditor"]),
        new("shortcuts_help", Loc.Instance["TrackerCmdShortcutsHelp"], "Shift+F1", Loc.Instance["TrackerCmdCatHelp"]),
    ];

    partial void OnCommandSearchTextChanged(string value) => RefreshFilteredCommands();

    public void RefreshFilteredCommands()
    {
        FilteredCommands.Clear();
        string q = (CommandSearchText ?? "").Trim();
        foreach (var cmd in AllCommands)
        {
            if (string.IsNullOrEmpty(q)
                || cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                || cmd.Shortcut.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(cmd);
            }
        }
    }

    public void OpenCommandPalette()
    {
        IsFindReplaceOpen = false;
        IsShortcutsHelpOpen = false;
        CommandSearchText = "";
        RefreshFilteredCommands();
        IsCommandPaletteOpen = true;
    }

    public void CloseCommandPalette() => IsCommandPaletteOpen = false;

    public void OpenFindReplace()
    {
        IsCommandPaletteOpen = false;
        IsShortcutsHelpOpen = false;
        if (FocusedInstrumentId > 0)
            FindInstHex = $"{FocusedInstrumentId:X2}";
        IsFindReplaceOpen = true;
    }

    public void CloseFindReplace() => IsFindReplaceOpen = false;

    public void ToggleShortcutsHelp()
    {
        bool next = !IsShortcutsHelpOpen;
        if (next)
        {
            IsCommandPaletteOpen = false;
            IsFindReplaceOpen = false;
        }
        IsShortcutsHelpOpen = next;
    }

    public void CloseAllOverlays()
    {
        IsCommandPaletteOpen = false;
        IsFindReplaceOpen = false;
        IsShortcutsHelpOpen = false;
    }

    public bool ExecuteBuiltInCommand(string id)
    {
        switch (id)
        {
            case "toggle_edit":
                IsEditMode = !IsEditMode;
                return true;
            case "add_subtune":
                AddNewSubtuneAsync().FireAndForget(context: "Tracker");
                return true;
            case "rename_subtune":
                BeginRenameSubtune();
                return true;
            case "clone_subtune":
                CloneCurrentSubtuneAsync().FireAndForget(context: "Tracker");
                return true;
            case "delete_subtune":
                DeleteCurrentSubtuneAsync().FireAndForget(context: "Tracker");
                return true;
            case "move_subtune_up":
                MoveCurrentSubtuneAsync(-1).FireAndForget(context: "Tracker");
                return true;
            case "move_subtune_down":
                MoveCurrentSubtuneAsync(+1).FireAndForget(context: "Tracker");
                return true;
            case "toggle_wide":
                IsWideMode = !IsWideMode;
                return true;
            case "play_from_start":
                _preview.Seek(0);
                _preview.PlayAsync().FireAndForget(context: "Tracker");
                return true;
            case "loop_pattern":
                LoopFocusedPattern();
                return true;
            case "panic":
                _preview.Panic();
                return true;
            case "mute_voice":
                _ = ToggleVoiceMuteAsync(SelectedChannel);
                return true;
            case "solo_voice":
                _ = SoloVoiceAsync(SelectedChannel);
                return true;
            case "audition_row":
                AuditionCurrentRowChord();
                return true;
            case "triad":
                ApplyCompositionHelper(0);
                return true;
            case "bordun":
                ApplyCompositionHelper(1);
                return true;
            case "humanize":
                ApplyGrooveHelper(0);
                return true;
            case "legato":
                ApplyGrooveHelper(1);
                return true;
            case "swing":
                ApplyGrooveHelper(2);
                return true;
            case "interp_fx":
                InterpolateFxInSelection();
                return true;
            case "select_all":
                SelectAllCycle();
                return true;
            case "mix_paste":
                PasteAtCursor(mix: true);
                return true;
            case "flood_selection":
                FloodSelection();
                return true;
            case "insert_row_all":
                InsertRowOnCurrentVoice(allVoices: true);
                return true;
            case "delete_row_all":
                DeleteRowOnCurrentVoice(allVoices: true);
                return true;
            case "expand_pattern":
                ExpandCurrentPattern();
                return true;
            case "shrink_pattern":
                ShrinkCurrentPattern();
                return true;
            case "apply_inst_selection":
                ApplyInstrumentFromDock(FocusedInstrumentId, forceAssign: true);
                return true;
            case "toggle_drums":
                ShowDrumSequencer = !ShowDrumSequencer;
                return true;
            case "toggle_regs":
                ShowRegisterInspector = !ShowRegisterInspector;
                return true;
            case "find_replace":
                OpenFindReplace();
                return true;
            case "next_conflict":
                JumpToNextFilterConflict();
                return true;
            case "bypass_edits":
                if (HasOverrides)
                    BypassEdits = !BypassEdits;
                return true;
            case "capture_notes":
                CaptureRecentNotesToCursor();
                return true;
            case "shortcuts_help":
                ToggleShortcutsHelp();
                return true;
            default:
                return false;
        }
    }

    // ───────────────────────────── Find & Replace (Ctrl+H) ─────────────────────────────

    public int ReplaceInstrumentInSong()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return 0;
        if (!byte.TryParse((FindInstHex ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte fromInst)
            || !byte.TryParse((ReplaceInstHex ?? "").Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte toInst))
            return 0;

        if (fromInst == 0 || toInst == 0 || fromInst > Gt2Constants.MaxInstruments || toInst > Gt2Constants.MaxInstruments || fromInst == toInst)
            return 0;

        int c0 = FindCurrentVoiceOnly ? Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1) : 0;
        int c1 = FindCurrentVoiceOnly ? c0 : snap.TotalVoices - 1;
        int count = 0;
        bool pushed = false;

        for (int ch = c0; ch <= c1; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = 0; r < snap.TotalRows; r++)
            {
                if (col[r].Inst != fromInst) continue;
                if (!pushed) { PushUndoState(); pushed = true; }
                var ov = GetOrCreateOverride(ch, r);
                ov.Inst = toInst;
                count++;
            }
        }

        if (count > 0)
            CommitLiveEdit(advanceRow: false, "Replace Instrument");
        return count;
    }

    public int StripAllFxInSelectionOrVoice()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return 0;

        int r0, r1, c0, c1;
        if (HasBlockSelection)
        {
            (r0, r1, c0, c1) = GetEffectiveSelectionRange();
            r0 = Math.Clamp(r0, 0, snap.TotalRows - 1);
            r1 = Math.Clamp(r1, r0, snap.TotalRows - 1);
            c0 = Math.Clamp(c0, 0, snap.TotalVoices - 1);
            c1 = Math.Clamp(c1, c0, snap.TotalVoices - 1);
        }
        else
        {
            r0 = 0;
            r1 = snap.TotalRows - 1;
            c0 = FindCurrentVoiceOnly || SelectedChannel >= 0
                ? Math.Clamp(SelectedChannel, 0, snap.TotalVoices - 1)
                : 0;
            c1 = c0;
        }

        int count = 0;
        bool pushed = false;
        for (int ch = c0; ch <= c1; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = r0; r <= r1; r++)
            {
                if (col[r].Cmd == 0 && col[r].Data == 0) continue;
                if (!pushed) { PushUndoState(); pushed = true; }
                var ov = GetOrCreateOverride(ch, r);
                ov.Cmd = 0;
                ov.Data = 0;
                count++;
            }
        }

        if (count > 0)
            CommitLiveEdit(advanceRow: false, "Strip FX");
        return count;
    }

    public bool JumpToNextFilterConflict()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return false;
        int start = Math.Clamp(SelectedRow, 0, snap.TotalRows - 1);
        for (int offset = 1; offset <= snap.TotalRows; offset++)
        {
            int r = (start + offset) % snap.TotalRows;
            for (int chip = 0; chip < snap.NumSids; chip++)
            {
                if (!snap.GetChipFilterStateAt(chip, r).HasConflict)
                    continue;
                int targetCh = (SelectedChannel / 3 == chip) ? SelectedChannel : chip * 3;
                SelectCell(r, targetCh, seekIfRequested: true);
                return true;
            }
        }
        return false;
    }

    // ───────────────────────────── 16-Step C64 Drum Sequencer ─────────────────────────────

    private void InitializeDrumTracks()
    {
        DrumTracks.Clear();
        DrumTracks.Add(CreateDrumTrack("Kick", 28, (byte)(Gt2Constants.NoteMin + 24)));      // C-2
        DrumTracks.Add(CreateDrumTrack("Snare", 28, (byte)(Gt2Constants.NoteMin + 38)));     // D-3
        DrumTracks.Add(CreateDrumTrack(Loc.Instance["TrackerDrumTambourine"], 28, (byte)(Gt2Constants.NoteMin + 54)));  // F#4
        DrumTracks.Add(CreateDrumTrack("Hi-Hat", 28, (byte)(Gt2Constants.NoteMin + 70)));    // A#5
        ApplyDrumPreset("estampie");
    }

    private static DrumTrackRowVm CreateDrumTrack(string name, int instId, byte note)
    {
        var row = new DrumTrackRowVm
        {
            Name = name,
            InstId = instId,
            DefaultGt2Note = note,
        };
        for (int i = 0; i < 16; i++)
            row.Steps.Add(new DrumStepVm { StepIndex = i });
        return row;
    }

    private static readonly string[] KickKeywords = ["kick", "bd", "bass drum", "bassdrum", "tom", "pauke"];
    private static readonly string[] SnareKeywords = ["snare", "sd", "rim"];
    private static readonly string[] PercKeywords = ["tamb", "perc", "clap", "cowbell", "shaker", "wood"];
    private static readonly string[] HatKeywords = ["hat", "hi-hat", "hihat", "hh", "cymb", "noise"];
    private static readonly string[] GenericDrumKeywords = ["perc", "drum", "kick", "snare", "hat", "clap", "tamb", "cymb", "noise"];

    private static bool MatchesNameKeyword(string? name, string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (var kw in keywords)
        {
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsDrumLikeInstrument(InstrumentDef ins) =>
        ins.IsAutotunedPerc
        || (ins.BaseProg is int bp && GmPrograms.AllPercProgs.Contains(bp))
        || MatchesNameKeyword(ins.Name, GenericDrumKeywords);

    private void ResolveDrumTrackInstruments(PreviewTrackerSnapshot snap)
    {
        if (DrumTracks.Count < 4) return;
        DrumTracks[0].InstId = ResolveDrumInst(snap, KickKeywords, static bp => bp is 47 or 116 or 117 or GmPrograms.PercTimpani);
        DrumTracks[1].InstId = ResolveDrumInst(snap, SnareKeywords, static bp => bp == GmPrograms.PercSnare);
        DrumTracks[2].InstId = ResolveDrumInst(snap, PercKeywords, static bp => bp is 115 or 118 or GmPrograms.PercTambourine or GmPrograms.PercWoodblock or GmPrograms.PercHighBell);
        DrumTracks[3].InstId = ResolveDrumInst(snap, HatKeywords, static bp => bp is 119 or GmPrograms.PercCymbal or GmPrograms.PercShaker);
        HasFallbackDrumInstruments = !DrumTracks.Any(t =>
            snap.FindInstrument(t.InstId) is { } ins && IsDrumLikeInstrument(ins));
    }

    private static int ResolveDrumInst(PreviewTrackerSnapshot snap, string[] keywords, Func<int, bool>? matchBaseProg = null)
    {
        foreach (var ins in snap.Instruments)
        {
            if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
            if (MatchesNameKeyword(ins.Name, keywords))
                return ins.Id;
        }
        if (matchBaseProg is not null)
        {
            foreach (var ins in snap.Instruments)
            {
                if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
                if (ins.BaseProg is int bp && matchBaseProg(bp))
                    return ins.Id;
            }
        }
        foreach (var ins in snap.Instruments)
        {
            if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
            if (IsDrumLikeInstrument(ins))
                return ins.Id;
        }
        return 1;
    }

    public int CreateStandardSidDrumKit()
    {
        var specs = new (
            string Name,
            string[] MatchKeywords,
            int BaseProg,
            Func<int, bool> MatchBaseProg,
            byte Ad,
            byte Sr,
            SidFontWtRow[] WtRows)[]
        {
            (
                "SID Kick",
                KickKeywords,
                GmPrograms.PercTimpani,
                static bp => bp is 47 or 116 or 117 or GmPrograms.PercTimpani,
                0x05,
                0x00,
                [new(0x81, 0xB8), new(0x11, 0xA4), new(0x11, 0x9C), new(0x11, 0x95), new(0x10, 0x90), new(0xFF, 0x00)]
            ),
            (
                "SID Snare",
                SnareKeywords,
                GmPrograms.PercSnare,
                static bp => bp == GmPrograms.PercSnare,
                0x06,
                0x00,
                [new(0x41, 0xA8), new(0x81, 0xC4), new(0x11, 0x9E), new(0x80, 0xBE), new(0xFF, 0x00)]
            ),
            (
                "SID Perc/Clap",
                PercKeywords,
                GmPrograms.PercTambourine,
                static bp => bp is 115 or 118 or GmPrograms.PercTambourine or GmPrograms.PercWoodblock or GmPrograms.PercHighBell,
                0x05,
                0x00,
                [new(0x81, 0xCA), new(0x81, 0xC6), new(0x81, 0xCE), new(0x80, 0xC2), new(0xFF, 0x00)]
            ),
            (
                "SID Hi-Hat",
                HatKeywords,
                GmPrograms.PercCymbal,
                static bp => bp is 119 or GmPrograms.PercCymbal or GmPrograms.PercShaker,
                0x02,
                0x00,
                [new(0x81, 0xD4), new(0x80, 0xD8), new(0xFF, 0x00)]
            ),
        };

        var snapBefore = Snapshot;
        if (snapBefore is not null)
            _session.EnsureTrackerBaselineArrangement(snapBefore);
        var before = _session.CaptureTrackerState(includeInstruments: true);

        int createdCount = 0;
        foreach (var spec in specs)
        {
            var existing = PreviewAudioService.LastSidInstruments;
            if (existing.Count >= Gt2Constants.MaxInstruments)
                break;
            bool alreadyPresent = existing.Any(i =>
                i.Id >= 1 && i.Id <= Gt2Constants.MaxInstruments
                && (MatchesNameKeyword(i.Name, spec.MatchKeywords)
                    || (i.BaseProg is int bp && spec.MatchBaseProg(bp))));
            if (alreadyPresent)
                continue;

            var created = PreviewAudioService.ImportInstrumentPatch(
                spec.Name,
                spec.Ad,
                spec.Sr,
                Gt2Constants.DefaultGateTimer,
                Gt2Constants.FirstWaveTestGate,
                vibDelay: 0,
                spec.WtRows,
                genome: null,
                filter: null);
            if (created is null)
                continue;
            created.BaseProg = spec.BaseProg;
            created.IsAutotunedPerc = true;
            PreviewAudioService.MarkInstrumentCustomized(created);
            createdCount++;
        }

        if (createdCount > 0)
        {
            ShowAllInstruments = true;
            if (snapBefore is not null)
            {
                var arr = GetActiveMutableArrangement()
                    ?? _session.TrackerBaselineArrangement
                    ?? (snapBefore.Patterns.Count > 0
                        ? MutableArrangementData.FromPatternsAndOrders(snapBefore.Patterns, snapBefore.ChannelOrders, snapBefore.ChannelLoopOrderIndices)
                        : null);
                if (arr is { Patterns.Count: > 0 })
                    RebuildSnapshotImmediate(arr);
            }
            if (Snapshot is { } updatedSnap)
            {
                RebuildInstrumentCards();
                ResolveDrumTrackInstruments(updatedSnap);
            }
            HasFallbackDrumInstruments = false;
            _session.MarkDirty();
            _preview.NotifySidInstrumentsRefreshed();
            var after = _session.CaptureTrackerState(includeInstruments: true);
            if (!_session.UndoHistory.IsRestoring)
            {
                _session.UndoHistory.Push(new DelegateUndoCommand(
                    "Create SID Drum Kit",
                    undo: () => _session.RestoreTrackerState(before),
                    redo: () => _session.RestoreTrackerState(after)));
            }
            VisualsChanged?.Invoke();
        }
        else if (Snapshot is { } curSnap)
        {
            ResolveDrumTrackInstruments(curSnap);
        }
        return createdCount;
    }

    public void ApplyDrumPreset(string preset)
    {
        if (DrumTracks.Count < 4) return;

        int[][] pattern = (preset ?? "").Trim().ToLowerInvariant() switch
        {
            "estampie" =>
            [
                [0, 6, 8],
                [4, 12],
                [2, 6, 10, 14],
                [0, 3, 6, 9, 12, 15],
            ],
            "march" =>
            [
                [0, 4, 8, 12],
                [4, 12, 14, 15],
                [0, 8],
                [2, 6, 10, 14],
            ],
            "waltz" =>
            [
                [0, 12],
                [4, 8],
                [2, 6, 10, 14],
                [4, 8, 12],
            ],
            "pop" =>
            [
                [0, 8, 10],
                [4, 12],
                [4, 12],
                [0, 2, 4, 6, 8, 10, 12, 14],
            ],
            _ => [[], [], [], []], // "clear"
        };

        for (int t = 0; t < 4; t++)
        {
            var activeSet = new HashSet<int>(pattern[t]);
            foreach (var step in DrumTracks[t].Steps)
                step.IsActive = activeSet.Contains(step.StepIndex);
        }
    }

    public void WriteDrumPatternToCurrentBar()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices)
            return;
        if (DrumTracks.Count < 4) return;

        var (barStart, barLen) = GetCurrentBarBlockRange();
        int stride = barLen >= 32 ? Math.Max(1, barLen / 16) : 1;
        int stepsToWrite = Math.Min(16, Math.Max(1, barLen / stride));

        PushUndoState();
        for (int step = 0; step < stepsToWrite; step++)
        {
            int row = barStart + step * stride;
            if (row < 0 || row >= snap.TotalRows) break;

            // Priority: Kick > Snare > Tamburin > Hi-Hat
            DrumTrackRowVm? chosen = null;
            for (int t = 0; t < DrumTracks.Count; t++)
            {
                if (step < DrumTracks[t].Steps.Count && DrumTracks[t].Steps[step].IsActive)
                {
                    chosen = DrumTracks[t];
                    break;
                }
            }

            var ov = GetOrCreateOverride(SelectedChannel, row);
            if (chosen is not null)
            {
                ov.Note = chosen.DefaultGt2Note;
                ov.Inst = (byte)Math.Clamp(chosen.InstId, 1, Gt2Constants.MaxInstruments);
            }
            else
            {
                ov.Note = Gt2Constants.NoteRest;
                ov.Inst = 0;
            }
        }

        CommitLiveEdit(advanceRow: false, "Drum Pattern");
    }
}
