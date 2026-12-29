using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed partial class DrumStepVm : ObservableObject
{
    public int StepIndex { get; init; }
    [ObservableProperty] private bool _isActive;
    public bool IsBeatStart => (StepIndex % 4) == 0;
}

public sealed partial class DrumTrackRowVm : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InstTag))]
    private int _instId = 28;
    public byte DefaultGt2Note { get; init; }
    public ObservableCollection<DrumStepVm> Steps { get; } = [];
    public string InstTag => $"#{InstId:X2} · {Gt2Formatter.FormatNote(DefaultGt2Note)}";
}

public sealed partial class TrackerViewModel
{
    public ObservableCollection<DrumTrackRowVm> DrumTracks { get; } = [];

    [ObservableProperty] private bool _showDrumSequencer;
    [ObservableProperty] private bool _hasFallbackDrumInstruments;

    public string DrumWriteBarTip => HasFallbackDrumInstruments
        ? Loc.Instance["TrackerDrumFallbackTip"]
        : Loc.Instance["TrackerDrumWriteBarTip"];

    partial void OnHasFallbackDrumInstrumentsChanged(bool value) => OnPropertyChanged(nameof(DrumWriteBarTip));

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
