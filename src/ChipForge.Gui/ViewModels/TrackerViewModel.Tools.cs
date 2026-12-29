using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ChipForge.Core;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class TrackerViewModel
{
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

    public void ExportInstrumentBank(string path) => InstrumentBankService.SerializeInstrumentBank(path);

    public int ImportInstrumentBank(string path)
    {
        var before = _session.CaptureTrackerState(includeInstruments: true);
        var (added, skipped) = InstrumentBankService.DeserializeAndApplyInstrumentBank(path);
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
}
