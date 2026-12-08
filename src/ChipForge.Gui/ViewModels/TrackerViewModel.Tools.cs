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

    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandSearchText = "";
    [ObservableProperty] private bool _isFindReplaceOpen;
    [ObservableProperty] private string _findInstHex = "01";
    [ObservableProperty] private string _replaceInstHex = "03";
    [ObservableProperty] private bool _findCurrentVoiceOnly;
    [ObservableProperty] private bool _isShortcutsHelpOpen;
    [ObservableProperty] private bool _showDrumSequencer;
    [ObservableProperty] private bool _hasFallbackDrumInstruments;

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

    public async Task ToggleVoiceMuteAsync(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count) return;
        _preview.Channels[ch].IsEnabled = !_preview.Channels[ch].IsEnabled;
        VisualsChanged?.Invoke();
        var st = PreviewAudioService.GetStatus();
        if (_session.HasMidi && !_preview.IsRendering)
            await _preview.RenderAndLoadAsync(st.CurrentSec, st.IsPlaying);
    }

    public async Task SoloVoiceAsync(int ch)
    {
        if (!_preview.IsSidPreview || ch < 0 || ch >= _preview.Channels.Count) return;
        bool alreadySolo = _preview.Channels.All(c => c.Index == ch ? c.IsEnabled : !c.IsEnabled);
        for (int i = 0; i < _preview.Channels.Count; i++)
            _preview.Channels[i].IsEnabled = alreadySolo || i == ch;
        VisualsChanged?.Invoke();
        var st = PreviewAudioService.GetStatus();
        if (_session.HasMidi && !_preview.IsRendering)
            await _preview.RenderAndLoadAsync(st.CurrentSec, st.IsPlaying);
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
            CommitLiveEdit(advanceRow: false);
        else if (_undoStack.Count > 0)
        {
            _undoStack.Pop();
            UpdateUndoFlags();
        }
    }

    public void AuditionInstrumentById(int instId)
    {
        if (Snapshot?.FindInstrument(instId) is { } ins)
            PreviewAudioService.AuditionSidInstrument(ins, 60, _session.Is6581, _session.Multispeed, 0.35f);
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
            var ov = GetOrCreateOverride(c0, r0);
            ov.Cmd = Gt2Constants.CmdFunkTempo;
            ov.Data = 0x01;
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
            CommitLiveEdit(advanceRow: false);
        else if (_undoStack.Count > 0)
        {
            _undoStack.Pop();
            UpdateUndoFlags();
        }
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

        var arpInst = PreviewAudioService.CreateCustomInstrument(arpLabel);
        arpInst.Ad = 0x19;
        arpInst.Sr = 0xC8;
        var wtSteps = new List<(byte Wave, byte Note)> { (0x41, 0x00) };
        foreach (int iv in intervals)
            wtSteps.Add((0x41, (byte)iv));
        PreviewAudioService.SetInstrumentWavetableSteps(arpInst, wtSteps);

        PushUndoState();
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
        CommitLiveEdit(advanceRow: false);
        AuditionInstrumentById(arpInst.Id);
        return true;
    }

    public sealed record SavedPatchEntry(string Name, byte Ad, byte Sr, byte GateTimer, byte FirstWave, List<byte[]> WtSteps);

    public void ExportInstrumentBank(string path)
    {
        var list = new List<SavedPatchEntry>();
        foreach (var ins in PreviewAudioService.LastSidInstruments)
        {
            var wt = PreviewAudioService.GetInstrumentWavetableSteps(ins)
                .Select(s => new[] { s.Wave, s.Note }).ToList();
            list.Add(new SavedPatchEntry(ins.Name, ins.Ad, ins.Sr, ins.GateTimer, ins.FirstWave, wt));
        }
        string json = JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    public int ImportInstrumentBank(string path)
    {
        string json = File.ReadAllText(path);
        var entries = JsonSerializer.Deserialize<List<SavedPatchEntry>>(json);
        if (entries is null || entries.Count == 0) return 0;

        int added = 0;
        foreach (var e in entries)
        {
            if (PreviewAudioService.LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
                break;
            var ins = PreviewAudioService.CreateCustomInstrument(e.Name);
            ins.Ad = e.Ad;
            ins.Sr = e.Sr;
            ins.GateTimer = e.GateTimer;
            ins.FirstWave = e.FirstWave;
            if (e.WtSteps is { Count: > 0 })
                PreviewAudioService.SetInstrumentWavetableSteps(ins, e.WtSteps.Select(a => (a[0], a[1])).ToList());
            PreviewAudioService.MarkInstrumentCustomized(ins);
            added++;
        }
        ShowAllInstruments = true;
        RebuildInstrumentCards();
        if (added > 0)
            _preview.NotifySidInstrumentsRefreshed();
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
        if (entry is not null)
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

    public void DuplicateCurrentOrderBlock()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;
        var (start, len) = GetCurrentBarBlockRange();
        if (start + len >= snap.TotalRows) return;

        PushUndoState();
        // Shift rows after the block down by len, then copy block into [start+len .. start+2*len-1]
        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = snap.TotalRows - 1; r >= start + len * 2; r--)
            {
                var src = col[r - len];
                WriteFullOverride(ch, r, src);
            }
            for (int i = 0; i < len && start + len + i < snap.TotalRows; i++)
            {
                var src = col[start + i];
                WriteFullOverride(ch, start + len + i, src);
            }
        }
        SelectedRow = Math.Min(snap.TotalRows - 1, start + len);
        CommitLiveEdit(advanceRow: false);
    }

    public void MoveCurrentOrderBlock(int deltaBlocks)
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || deltaBlocks == 0) return;
        var (start, len) = GetCurrentBarBlockRange();
        int target = start + deltaBlocks * len;
        if (target < 0 || target + len > snap.TotalRows) return;

        PushUndoState();
        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int i = 0; i < len; i++)
            {
                var a = col[start + i];
                var b = col[target + i];
                WriteFullOverride(ch, start + i, b);
                WriteFullOverride(ch, target + i, a);
            }
        }
        SelectedRow = target;
        CommitLiveEdit(advanceRow: false);
    }

    public void DeleteCurrentOrderBlock()
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0) return;
        var (start, len) = GetCurrentBarBlockRange();

        PushUndoState();
        var empty = new TrackerRow { Note = Gt2Constants.NoteRest };
        for (int ch = 0; ch < snap.TotalVoices; ch++)
        {
            var col = snap.ChannelRows[ch];
            for (int r = start; r < snap.TotalRows - len; r++)
                WriteFullOverride(ch, r, col[r + len]);
            for (int r = Math.Max(start, snap.TotalRows - len); r < snap.TotalRows; r++)
                WriteFullOverride(ch, r, empty);
        }
        CommitLiveEdit(advanceRow: false);
    }

    private void WriteFullOverride(int ch, int row, TrackerRow src)
    {
        var ov = GetOrCreateOverride(ch, row);
        ov.Note = src.Note;
        ov.Inst = src.Inst;
        ov.Cmd = src.Cmd;
        ov.Data = src.Data;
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
        TablesBudgetText = $"WT {m.WtRows} · PT {m.PtRows} · FT {m.FtRows} / {m.MaxTableRows}";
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

    public void UpdateLiveRegisterStrip(int refRow)
    {
        if (Snapshot is not { } snap || snap.TotalRows <= 0 || SelectedChannel < 0 || SelectedChannel >= snap.TotalVoices)
        {
            LiveRegisterStrip = "";
            return;
        }

        var s = snap.GetVoiceRegisterSummaryAt(SelectedChannel, refRow);
        int regBase = 0xD400 + (s.Channel / 3) * 0x20 + (s.Channel % 3) * 7;
        string waveTxt = Gt2Formatter.FormatWaveShort(s.WaveBits);
        if (s.GateOn)
            waveTxt = waveTxt == "—" ? "GATE" : $"{waveTxt}+GATE";

        LiveRegisterStrip = $"${regBase:X4} · V{s.Channel + 1} · {s.NoteText} · WAVE {waveTxt} · AD {s.Ad:X2} · SR {s.Sr:X2} · FLT {s.FilterTag}";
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
        new("toggle_edit", Loc.Instance["TrackerCmdToggleEdit"], "Space", Loc.Instance["TrackerCmdCatEditor"]),
        new("toggle_wide", Loc.Instance["TrackerCmdToggleWide"], "", Loc.Instance["TrackerCmdCatView"]),
        new("audition_row", Loc.Instance["TrackerCmdAuditionRow"], "Alt+Space", Loc.Instance["TrackerCmdCatPlayback"]),
        new("pack_arp", Loc.Instance["TrackerCmdPackArp"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("triad", Loc.Instance["TrackerCmdTriad"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("bordun", Loc.Instance["TrackerCmdBordun"], "", Loc.Instance["TrackerCmdCatComp"]),
        new("humanize", Loc.Instance["TrackerCmdHumanize"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("legato", Loc.Instance["TrackerCmdLegato"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("swing", Loc.Instance["TrackerCmdSwing"], "", Loc.Instance["TrackerCmdCatGroove"]),
        new("interp_fx", Loc.Instance["TrackerCmdInterpFx"], "Ctrl+I", Loc.Instance["TrackerCmdCatEditor"]),
        new("toggle_drums", Loc.Instance["TrackerCmdToggleDrums"], "", Loc.Instance["TrackerCmdCatTools"]),
        new("find_replace", Loc.Instance["TrackerCmdFindReplace"], "Ctrl+H", Loc.Instance["TrackerCmdCatTools"]),
        new("next_conflict", Loc.Instance["TrackerCmdNextConflict"], "", Loc.Instance["TrackerCmdCatDiag"]),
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
            case "toggle_wide":
                IsWideMode = !IsWideMode;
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
            case "toggle_drums":
                ShowDrumSequencer = !ShowDrumSequencer;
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
            CommitLiveEdit(advanceRow: false);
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
            CommitLiveEdit(advanceRow: false);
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

    private void ResolveDrumTrackInstruments(PreviewTrackerSnapshot snap)
    {
        if (DrumTracks.Count < 4) return;
        DrumTracks[0].InstId = ResolveDrumInst(snap, ["pauke", "kick", "bassdrum"]);
        DrumTracks[1].InstId = ResolveDrumInst(snap, ["snare", "tabor", "kastagn"]);
        DrumTracks[2].InstId = ResolveDrumInst(snap, ["tamburin", "tamb"]);
        DrumTracks[3].InstId = ResolveDrumInst(snap, ["schell", "hat", "hi-hat", "hihat", "cymbal"]);
        HasFallbackDrumInstruments = DrumTracks.All(t => t.InstId == 1)
            && !snap.Instruments.Any(i => i.Id == 1 && (
                i.Name.Contains("perc", StringComparison.OrdinalIgnoreCase)
                || i.Name.Contains("drum", StringComparison.OrdinalIgnoreCase)
                || i.Name.Contains("kick", StringComparison.OrdinalIgnoreCase)
                || i.Name.Contains("snare", StringComparison.OrdinalIgnoreCase)));
    }

    private static int ResolveDrumInst(PreviewTrackerSnapshot snap, string[] keywords)
    {
        foreach (var ins in snap.Instruments)
        {
            if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
            foreach (var kw in keywords)
                if (ins.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    return ins.Id;
        }
        if (snap.FindInstrument(28) is not null)
            return 28;
        foreach (var ins in snap.Instruments)
        {
            if (ins.Id < 1 || ins.Id > Gt2Constants.MaxInstruments) continue;
            if (ins.Name.Contains("perc", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("drum", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("tamb", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("pauke", StringComparison.OrdinalIgnoreCase)
                || ins.Name.Contains("schell", StringComparison.OrdinalIgnoreCase))
                return ins.Id;
        }
        return 1;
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

        CommitLiveEdit(advanceRow: false);
    }
}
