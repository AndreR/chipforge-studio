using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;

namespace ChipForge.Gui.ViewModels;

public sealed partial class SidFontViewModel
{
    private sealed record ShowcaseSpan(float StartSec, float EndSec, int RegIdx, int VelIdx, int DurIdx, int ArtIdx, string Label);

    private CancellationTokenSource? _speedCompareCts;
    private readonly Stopwatch _showcaseClock = new();
    private DispatcherTimer? _showcaseTimer;
    private List<ShowcaseSpan> _showcaseSpans = [];
    private readonly List<(float StartSec, float EndSec, int Multispeed)> _speedCompareSpans = [];
    private float _showcaseTotalSec;

    [ObservableProperty] private string _showcaseStatusText = "";
    partial void OnShowcaseStatusTextChanged(string value) => OnPropertyChanged(nameof(IsShowcasePlaying));
    public bool IsShowcasePlaying => !string.IsNullOrEmpty(ShowcaseStatusText);

    private static bool IsMonophonicMultiVoiceTier(string kind) =>
        kind is SidFontTierKinds.SameChip2v
            or SidFontTierKinds.SameChip3v
            or SidFontTierKinds.CrossSid4v
            or SidFontTierKinds.CrossSid6v;

    private static float[] RenderSf2ReferenceMonoForEntry(
        string sf2,
        SidFontEntry entry,
        int pitch,
        float gate,
        int midiVel,
        bool isLegato)
    {
        if (entry.ComboLayers is { Count: >= 2 } comboLayers)
        {
            return SidFontRenderer.RenderSf2ComboReferenceMono(
                sf2,
                comboLayers,
                pitch,
                gate,
                MathF.Max(0.35f, gate + 0.55f),
                SidFontAuditionService.SampleRate,
                (byte)Math.Clamp(midiVel, 1, 127));
        }

        bool isPerc = entry.GmPercNote is not null;
        int progOrPerc = entry.GmPercNote ?? entry.GmProgram ?? 0;
        return SidFontRenderer.RenderSf2ReferenceMono(sf2, progOrPerc, isPerc, pitch, gate, midiVelocity: midiVel, legato: isLegato);
    }

    private void PlayTierSequence(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        int multispeed,
        float? totalSecOverride = null)
    {
        float maxEnd = totalSecOverride ?? (notes.Count > 0 ? notes.Max(n => n.StartSec + n.GateSec + 0.65f) : 0.35f);
        SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
            tiers,
            notes,
            totalSec: MathF.Max(0.35f, maxEnd),
            multispeed: multispeed,
            sampleRate: (int)SidFontAuditionService.SampleRate,
            aaDecimation: true,
            viceStereoMode: _session.ViceStereoModeIndex,
            centerChipIndex: _session.NumSids >= 3 ? 2 : 0);
    }

    private Task PlayTierSequenceAsync(
        IReadOnlyList<SidFontTier> tiers,
        IReadOnlyList<SidSequenceNoteInput> notes,
        int multispeed,
        float? totalSecOverride = null,
        CancellationToken cancellationToken = default)
    {
        float maxEnd = totalSecOverride ?? (notes.Count > 0 ? notes.Max(n => n.StartSec + n.GateSec + 0.65f) : 0.35f);
        int mode = _session.ViceStereoModeIndex;
        int centerChip = _session.NumSids >= 3 ? 2 : 0;
        return Task.Run(() => SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
            tiers,
            notes,
            totalSec: MathF.Max(0.35f, maxEnd),
            multispeed: multispeed,
            sampleRate: (int)SidFontAuditionService.SampleRate,
            aaDecimation: true,
            viceStereoMode: mode,
            centerChipIndex: centerChip), cancellationToken);
    }

    private void PlayAudition(float[] interleavedStereo)
    {
        if (interleavedStereo.Length < 2) return;
        int mode = _session.ViceStereoModeIndex;
        if (mode == 0)
        {
            var monoOut = new float[interleavedStereo.Length];
            for (int i = 0; i + 1 < interleavedStereo.Length; i += 2)
            {
                float m = 0.5f * (interleavedStereo[i] + interleavedStereo[i + 1]);
                monoOut[i] = m;
                monoOut[i + 1] = m;
            }
            PreviewAudioService.LoadStereoPcmAndPlay(monoOut, SidFontAuditionService.SampleRate, mode);
            return;
        }
        if (mode == 2)
        {
            var cross = new float[interleavedStereo.Length];
            for (int i = 0; i + 1 < interleavedStereo.Length; i += 2)
            {
                float l = interleavedStereo[i];
                float r = interleavedStereo[i + 1];
                cross[i] = Math.Clamp(0.85f * l + 0.25f * r, -1f, 1f);
                cross[i + 1] = Math.Clamp(0.85f * r + 0.25f * l, -1f, 1f);
            }
            PreviewAudioService.LoadStereoPcmAndPlay(cross, SidFontAuditionService.SampleRate, mode);
            return;
        }
        PreviewAudioService.LoadStereoPcmAndPlay(interleavedStereo, SidFontAuditionService.SampleRate, mode);
    }

    public void AuditionSingleNote()
    {
        if (ActiveTier is not { } tier) return;
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
        int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
        PlayTierSequence(
            [tier],
            [new SidSequenceNoteInput(0f, gate, pitch, vel, Channel: 0)],
            ms);
    }

    public void AuditionSf2Reference()
    {
        var sf2 = ResolveSf2Path();
        if (SelectedEntry is not { } item || string.IsNullOrWhiteSpace(sf2)) return;
        float[] mono = RenderSf2ReferenceMonoForEntry(
            sf2,
            item.Entry,
            ResolveAuditPitch(),
            ResolveAuditGateSec(),
            ResolveAuditMidiVelocity(),
            ResolveAuditIsLegato());
        if (mono.Length > 0)
            PlayAudition(SidFontRenderer.MonoToStereo(mono));
    }

    public void AuditionAbCompare()
    {
        if (ActiveTier is not { } tier || SelectedEntry is not { } item) return;
        var sf2 = ResolveSf2Path();
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
        int midiVel = ResolveAuditMidiVelocity();
        bool isLegato = ResolveAuditIsLegato();
        int ms = item.Pack.GetActiveMultispeed();

        var sidStereo = SidFontAuditionService.RenderStereoNote(tier, pitch, gate, vel, ms);
        if (string.IsNullOrWhiteSpace(sf2))
        {
            PlayAudition(sidStereo);
            return;
        }
        float[] sf2Mono = RenderSf2ReferenceMonoForEntry(sf2, item.Entry, pitch, gate, midiVel, isLegato);
        var sf2Stereo = SidFontRenderer.MonoToStereo(sf2Mono);
        var ab = SidFontRenderer.ConcatStereoWithGap(sf2Stereo, sidStereo, gapSec: 0.22f);
        PlayAudition(ab);
    }

    public async Task AuditionSpeedCompare()
    {
        if (SelectedEntry is not { } item) return;

        bool isPerc = IsPercussionEntry(item);
        string reg = isPerc ? "any" : RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        string dur = isPerc ? "short" : DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        string vel = VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        string art = ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float auditVel = ResolveAuditVelocity();
        float totalSec = MathF.Max(0.35f, gate + 0.65f);

        ClearShowcaseHighlight();
        var cts = new CancellationTokenSource();
        _speedCompareCts = cts;
        var ct = cts.Token;

        try
        {
            if (EnsureAllDeclaredProfilesLoaded())
                RefreshAvailableSpeedVariants();

            var variants = _stack.GetSpeedVariantsById(item.Id);
            if (variants.Count < 2) return;
            foreach (var (ms, entry, pack) in variants)
            {
                if (ct.IsCancellationRequested) break;
                var res = SidFontStack.ResolveCell(entry, reg, dur, vel, art);
                if (res is null) continue;
                string primaryChip = ResolveChipForMultispeed(pack, ms);
                var tier = ResolveEffectiveTierForCell(res.Value.Cell, primaryChip, SelectedTierKind);
                if (tier is null) continue;

                foreach (var opt in AvailableSpeedVariants)
                    opt.IsPlaying = opt.Multispeed == ms;

                await PlayTierSequenceAsync(
                    [tier],
                    [new SidSequenceNoteInput(0f, gate, pitch, auditVel, Channel: 0)],
                    ms,
                    totalSec,
                    ct);

                if (ct.IsCancellationRequested) break;
                await Task.Delay(TimeSpan.FromSeconds(totalSec + 0.14f), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_speedCompareCts, cts))
            {
                _speedCompareCts = null;
                foreach (var opt in AvailableSpeedVariants)
                    if (opt.IsPlaying)
                        opt.IsPlaying = false;
            }
            cts.Dispose();
        }
    }

    public void AuditionChordOrPattern()
    {
        if (ActiveTier is not { } tier) return;
        int root = ResolveAuditPitch();
        float vel = SelectedVelocityIndex switch { 0 => 0.48f, 2 => 0.98f, _ => 0.78f };
        int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
        bool isPerc = SelectedEntry?.Entry.GmPercNote is not null;
        bool monoOnly = IsMonophonicMultiVoiceTier(tier.Kind);

        List<SidSequenceNoteInput> notes = isPerc
            ? [
                new(0.00f, 0.18f, root, vel,        Channel: 0),
                new(0.25f, 0.18f, root, vel * 0.8f, Channel: 0),
                new(0.50f, 0.18f, root, vel,        Channel: 0),
                new(0.75f, 0.22f, root, vel * 0.9f, Channel: 0),
              ]
            : monoOnly
                ? [
                    // Multi-voice-per-chip tier (Same-Chip 2V/3V or Cross-SID 4V/6V): play monophonic on Channel 0
                    new(0.00f, 0.20f, root,     vel,         Channel: 0),
                    new(0.22f, 0.20f, root + 4, vel * 0.90f, Channel: 0),
                    new(0.44f, 0.35f, root + 7, vel * 0.95f, Channel: 0),
                    new(0.86f, 0.85f, root,     vel * 0.85f, Channel: 0),
                  ]
                : [
                    // 3-note arpeggio on channels 0..2 followed by a 3-voice chord re-triggering channels 0..2
                    new(0.00f, 0.35f, root,     vel,         Channel: 0),
                    new(0.22f, 0.35f, root + 4, vel * 0.90f, Channel: 1),
                    new(0.44f, 0.40f, root + 7, vel * 0.95f, Channel: 2),
                    new(0.86f, 0.85f, root,     vel * 0.85f, Channel: 0),
                    new(0.86f, 0.85f, root + 4, vel * 0.80f, Channel: 1),
                    new(0.86f, 0.85f, root + 7, vel * 0.85f, Channel: 2),
                  ];

        PlayTierSequence([tier], notes, ms);
    }

    public async Task AuditionTestMelody()
    {
        if (ActiveTier is not { } tier) return;
        try
        {
            int root = ResolveAuditPitch();
            float vel = ResolveAuditVelocity();
            bool isLegato = ResolveAuditIsLegato();
            string durBand = ActiveCell?.Duration ?? DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
            int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
            bool isPerc = SelectedEntry?.Entry.GmPercNote is not null;

            // Keep bass (root - 12) and high melody (root + 12) in a clean SID pitch range while respecting low/mid/high
            if (!isPerc)
                root = Math.Clamp(root, 48, 79);

            List<SidSequenceNoteInput> notes;
            if (isPerc)
            {
                float stepScale = durBand switch { "short" => 0.78f, "sustained" => 1.35f, _ => 1.0f };
                float g1 = 0.16f * stepScale;
                float s1 = 0.34f * stepScale;
                float t2 = s1 * 4f + 0.14f;
                float t3 = t2 + 1.15f * stepScale;
                notes =
                [
                    // 1V: steady pulse (monophonic channel 0 — each hit cuts off the previous tail)
                    new(0.00f,          g1, root, vel,         Channel: 0),
                    new(s1,             g1, root, vel * 0.85f, Channel: 0),
                    new(s1 * 2f,        g1, root, vel,         Channel: 0),
                    new(s1 * 3f,        g1, root, vel * 0.85f, Channel: 0),
                    // 2V: syncopated double hits
                    new(t2,                     0.14f * stepScale, root, vel,         Channel: 0),
                    new(t2 + 0.18f * stepScale, 0.12f * stepScale, root, vel * 0.72f, Channel: 0),
                    new(t2 + 0.52f * stepScale, 0.14f * stepScale, root, vel,         Channel: 0),
                    new(t2 + 0.70f * stepScale, 0.12f * stepScale, root, vel * 0.78f, Channel: 0),
                    // 3V: dense roll + accent
                    new(t3,                     0.10f * stepScale, root, vel * 0.70f, Channel: 0),
                    new(t3 + 0.13f * stepScale, 0.10f * stepScale, root, vel * 0.82f, Channel: 0),
                    new(t3 + 0.26f * stepScale, 0.10f * stepScale, root, vel * 0.92f, Channel: 0),
                    new(t3 + 0.40f * stepScale, 0.24f * stepScale, root, vel,         Channel: 0),
                ];
            }
            else
            {
                // Adapt phrasing tempo & note durations directly to real tuned short (0.18s) / long (1.00s) / sustained (2.40s) + retrigger / legato
                (float step1, float step2, float step3, float finalGate, float partGap) = durBand switch
                {
                    "short"     => (0.22f, 0.24f, 0.28f, 0.36f, 0.16f),
                    "sustained" => (1.35f, 1.80f, 2.20f, 2.60f, 0.40f),
                    _           => (0.65f, 0.85f, 1.00f, 1.35f, 0.28f),
                };
                // Legato overlaps slightly on the same channel (bound phrasing); retrigger leaves a crisp gate-off breath
                float duty = isLegato ? 1.03f : 0.82f;
                float g1 = step1 * duty;
                float g2 = step2 * duty;
                float g3 = step3 * duty;

                float p1End = step1 * 3f + step1 * 1.25f;
                float p2Start = p1End + partGap;
                float p2End = p2Start + step2 * 3f + step2 * 1.20f;
                float p3Start = p2End + partGap;

                bool monoOnly = IsMonophonicMultiVoiceTier(tier.Kind);
                notes = monoOnly
                    ? [
                        // Part 1: 1-voice solo phrase on Channel 0
                        new(0.00f,       g1,            root,     vel,         Channel: 0),
                        new(step1,       g1,            root + 2, vel * 0.92f, Channel: 0),
                        new(step1 * 2f,  g1,            root + 4, vel * 0.95f, Channel: 0),
                        new(step1 * 3f,  step1 * 1.25f, root + 7, vel,         Channel: 0),

                        // Part 2: Suppress harmony Channel 1 (multi-voice-per-chip tier is monophonic per chip)
                        new(p2Start,              g2,            root + 7, vel,         Channel: 0),
                        new(p2Start + step2,      g2,            root + 5, vel * 0.95f, Channel: 0),
                        new(p2Start + step2 * 2f, g2,            root + 4, vel * 0.95f, Channel: 0),
                        new(p2Start + step2 * 3f, step2 * 1.20f, root + 2, vel * 0.92f, Channel: 0),

                        // Part 3: Suppress lower chord voices; keep lead melody on Channel 0
                        new(p3Start,              g3,        root + 7,  vel * 0.95f, Channel: 0),
                        new(p3Start + step3,      g3,        root + 9,  vel * 0.95f, Channel: 0),
                        new(p3Start + step3 * 2f, g3,        root + 7,  vel * 0.96f, Channel: 0),
                        new(p3Start + step3 * 3f, finalGate, root + 12, vel,         Channel: 0),
                      ]
                    : [
                        // Part 1: 1-voice solo phrase on Channel 0 (true monophonic cutoff / hard-restart)
                        new(0.00f,       g1,            root,     vel,         Channel: 0),
                        new(step1,       g1,            root + 2, vel * 0.92f, Channel: 0),
                        new(step1 * 2f,  g1,            root + 4, vel * 0.95f, Channel: 0),
                        new(step1 * 3f,  step1 * 1.25f, root + 7, vel,         Channel: 0),

                        // Part 2: 2-voice harmony on Channels 0 & 1
                        new(p2Start,              g2,            root + 7, vel,         Channel: 0), new(p2Start,              g2,            root + 4, vel * 0.82f, Channel: 1),
                        new(p2Start + step2,      g2,            root + 5, vel * 0.95f, Channel: 0), new(p2Start + step2,      g2,            root + 2, vel * 0.80f, Channel: 1),
                        new(p2Start + step2 * 2f, g2,            root + 4, vel * 0.95f, Channel: 0), new(p2Start + step2 * 2f, g2,            root,     vel * 0.82f, Channel: 1),
                        new(p2Start + step2 * 3f, step2 * 1.20f, root + 2, vel * 0.92f, Channel: 0), new(p2Start + step2 * 3f, step2 * 1.20f, root - 3, vel * 0.78f, Channel: 1),

                        // Part 3: 3-voice polyphonic cadence I -> IV -> V -> I on Channels 0, 1, 2
                        new(p3Start,              g3,        root - 12, vel * 0.82f, Channel: 0), new(p3Start,              g3,        root + 4,  vel * 0.80f, Channel: 1), new(p3Start,              g3,        root + 7,  vel * 0.95f, Channel: 2),
                        new(p3Start + step3,      g3,        root - 7,  vel * 0.82f, Channel: 0), new(p3Start + step3,      g3,        root + 5,  vel * 0.80f, Channel: 1), new(p3Start + step3,      g3,        root + 9,  vel * 0.95f, Channel: 2),
                        new(p3Start + step3 * 2f, g3,        root - 5,  vel * 0.84f, Channel: 0), new(p3Start + step3 * 2f, g3,        root + 2,  vel * 0.80f, Channel: 1), new(p3Start + step3 * 2f, g3,        root + 7,  vel * 0.96f, Channel: 2),
                        new(p3Start + step3 * 3f, finalGate, root - 12, vel * 0.85f, Channel: 0), new(p3Start + step3 * 3f, finalGate, root + 4,  vel * 0.82f, Channel: 1), new(p3Start + step3 * 3f, finalGate, root + 12, vel,         Channel: 2),
                      ];
            }

            if (notes.Count > 0 && ReferenceEquals(ActiveTier, tier))
                await PlayTierSequenceAsync([tier], notes, ms);
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    /// <summary>
    /// Plays a full-range musical showcase piece that dynamically switches between resolved cells
    /// (Low/Mid/High × Short/Long/Sustained × Soft/Mid/Hard × Retrigger/Legato) using
    /// <see cref="SidFontAuditionService.RenderMultiTierStereoSequence"/> and highlights the active
    /// cell(s) live in the Sampler-Map.
    /// </summary>
    public async Task AuditionFullMatrixShowcase()
    {
        if (SelectedEntry is not { } item || ActiveTier is not { } fallbackTier) return;
        try
        {
            ClearShowcaseHighlight();

            string preferredKind = SelectedTierKind;
            int ms = item.Pack.GetActiveMultispeed();
            bool isPerc = item.Entry.GmPercNote is not null;
            int percNote = item.Entry.GmPercNote ?? 36;

            var tiers = new List<SidFontTier>();
            var tierMap = new Dictionary<SidFontTier, int>();
            int RegisterTier(string reg, string dur, string vel, string art)
            {
                var cell = FindBestMatchingCell(item.Entry.Cells, reg, dur, vel, art);
                SidFontTier resolved = cell?.Tiers.FirstOrDefault(t => string.Equals(t.Kind, preferredKind, StringComparison.OrdinalIgnoreCase))
                                       ?? cell?.Tiers.OrderBy(t => t.Loss).FirstOrDefault()
                                       ?? fallbackTier;
                if (!tierMap.TryGetValue(resolved, out int idx))
                {
                    idx = tiers.Count;
                    tiers.Add(resolved);
                    tierMap[resolved] = idx;
                }
                return idx;
            }

            var notes = new List<SidSequenceNoteInput>();
            var spans = new List<ShowcaseSpan>();
            float t = 0f;

            if (isPerc)
            {
                int tiShortSoft = RegisterTier("mid", "short", "soft", "retrigger");
                int tiShortMid  = RegisterTier("mid", "short", "mid",  "retrigger");
                int tiShortHard = RegisterTier("mid", "short", "hard", "retrigger");
                int tiLongMid   = RegisterTier("mid", "long",  "mid",  "retrigger");
                int tiLongHard  = RegisterTier("mid", "long",  "hard", "retrigger");

                spans.Add(new(t, t + 0.92f, 1, 0, 0, 0, Loc.Instance["SidFontShowPerc1"]));
                for (int k = 0; k < 4; k++)
                    notes.Add(new(t + k * 0.22f, 0.16f, percNote, 0.45f, Channel: 0, TierIndex: tiShortSoft));
                t += 1.02f;

                spans.Add(new(t, t + 0.92f, 1, 1, 0, 0, Loc.Instance["SidFontShowPerc2"]));
                for (int k = 0; k < 4; k++)
                    notes.Add(new(t + k * 0.22f, 0.18f, percNote, 0.78f, Channel: 0, TierIndex: tiShortMid));
                t += 1.02f;

                spans.Add(new(t, t + 0.92f, 1, 2, 0, 0, Loc.Instance["SidFontShowPerc3"]));
                for (int k = 0; k < 4; k++)
                    notes.Add(new(t + k * 0.22f, 0.18f, percNote, 1.00f, Channel: 0, TierIndex: tiShortHard));
                t += 1.05f;

                spans.Add(new(t, t + 1.80f, 1, 1, 1, 0, Loc.Instance["SidFontShowPerc4"]));
                notes.Add(new(t + 0.00f, 0.85f, percNote, 0.78f, Channel: 0, TierIndex: tiLongMid));
                notes.Add(new(t + 0.92f, 0.85f, percNote, 0.82f, Channel: 0, TierIndex: tiLongMid));
                t += 1.90f;

                spans.Add(new(t, t + 2.10f, 1, 2, 1, 0, Loc.Instance["SidFontShowPerc5"]));
                notes.Add(new(t + 0.00f, 0.90f, percNote, 0.95f, Channel: 0, TierIndex: tiLongHard));
                notes.Add(new(t + 0.96f, 1.10f, percNote, 1.00f, Channel: 0, TierIndex: tiLongHard));
                t += 2.25f;
            }
            else
            {
                // Cohesive Baroque Canon in C (Pachelbel-inspired I–V–vi–iii–IV–I–IV–V–I)
                // naturally stepping through Low/Mid/High × Short/Long/Sustained × Soft/Mid/Hard × Retrigger/Legato.
                int tiLowLongSoft    = RegisterTier("low",  "long",      "soft", "retrigger");
                int tiLowLongMid     = RegisterTier("low",  "long",      "mid",  "retrigger");
                int tiLowLongHard    = RegisterTier("low",  "long",      "hard", "retrigger");
                int tiLowShortMid    = RegisterTier("low",  "short",     "mid",  "retrigger");
                int tiMidShortMid    = RegisterTier("mid",  "short",     "mid",  "retrigger");
                int tiHighShortHard  = RegisterTier("high", "short",     "hard", "retrigger");
                int tiMidLongSoftLeg = RegisterTier("mid",  "long",      "soft", "legato");
                int tiMidLongHard    = RegisterTier("mid",  "long",      "hard", "retrigger");
                int tiHighLongMidLeg = RegisterTier("high", "long",      "mid",  "legato");
                int tiLowSustSoft    = RegisterTier("low",  "sustained", "soft", "retrigger");
                int tiMidSustSoft    = RegisterTier("mid",  "sustained", "soft", "retrigger");
                int tiHighSustSoft   = RegisterTier("high", "sustained", "soft", "retrigger");
                int tiLowSustHard    = RegisterTier("low",  "sustained", "hard", "retrigger");
                int tiMidSustHard    = RegisterTier("mid",  "sustained", "hard", "retrigger");
                int tiHighSustHard   = RegisterTier("high", "sustained", "hard", "retrigger");

                // 1/6 Intro: Iconic descending ground bass (C3 → G2 → A2 → E2), Low · Long · Soft (1V)
                const float beatLong = 0.92f;
                spans.Add(new(t, t + beatLong * 4f, 0, 0, 1, 0, Loc.Instance["SidFontShowIntro"]));
                int[] groundBass = [48, 43, 45, 40];
                for (int i = 0; i < 4; i++)
                    notes.Add(new(t + i * beatLong, 0.84f, groundBass[i], 0.48f, Channel: 0, TierIndex: tiLowLongSoft));
                t += beatLong * 4f;

                // 2/6 Cantabile Theme: Descending legato melody (E4 → D4 → C4 → B3) over ground bass (2V)
                spans.Add(new(t, t + beatLong * 4f, 0, 1, 1, 0, Loc.Instance["SidFontShowTheme"]));
                spans.Add(new(t, t + beatLong * 4f, 1, 0, 1, 1, Loc.Instance["SidFontShowTheme"]));
                int[] themeMid = [64, 62, 60, 59];
                for (int i = 0; i < 4; i++)
                {
                    notes.Add(new(t + i * beatLong, 0.86f, groundBass[i], 0.72f, Channel: 0, TierIndex: tiLowLongMid));
                    notes.Add(new(t + i * beatLong, 0.95f, themeMid[i],   0.52f, Channel: 1, TierIndex: tiMidLongSoftLeg));
                }
                t += beatLong * 4f;

                // 3/6 Baroque Staccato Variation: IV – I – IV – V dancing across Low/Mid/High Short cells (3V)
                const float eighth = 0.23f;
                (int Bass, int Mid1, int Mid2, int High1, int High2)[] staccBars =
                [
                    (41, 57, 60, 77, 81), // F major
                    (48, 64, 67, 79, 76), // C major
                    (41, 57, 60, 77, 74), // F major -> D
                    (43, 59, 62, 79, 83), // G major
                ];
                float staccLen = staccBars.Length * 4 * eighth;
                spans.Add(new(t, t + staccLen, 0, 1, 0, 0, Loc.Instance["SidFontShowVar"]));
                spans.Add(new(t, t + staccLen, 1, 1, 0, 0, Loc.Instance["SidFontShowVar"]));
                spans.Add(new(t, t + staccLen, 2, 2, 0, 0, Loc.Instance["SidFontShowVar"]));
                foreach (var bar in staccBars)
                {
                    notes.Add(new(t + 0 * eighth, 0.19f, bar.Bass,  0.76f, Channel: 0, TierIndex: tiLowShortMid));
                    notes.Add(new(t + 1 * eighth, 0.17f, bar.Mid1,  0.76f, Channel: 1, TierIndex: tiMidShortMid));
                    notes.Add(new(t + 2 * eighth, 0.19f, bar.Bass,  0.72f, Channel: 0, TierIndex: tiLowShortMid));
                    notes.Add(new(t + 2 * eighth, 0.17f, bar.High1, 0.98f, Channel: 2, TierIndex: tiHighShortHard));
                    notes.Add(new(t + 3 * eighth, 0.17f, bar.Mid2,  0.78f, Channel: 1, TierIndex: tiMidShortMid));
                    notes.Add(new(t + 3 * eighth, 0.17f, bar.High2, 0.96f, Channel: 2, TierIndex: tiHighShortHard));
                    t += 4 * eighth;
                }

                // 4/6 Climax: Full 3-voice fortissimo chorale with soaring high legato line (C6 → B5 → A5 → G5)
                const float climaxBeat = 0.94f;
                int[] climaxHigh = [84, 83, 81, 79];
                spans.Add(new(t, t + climaxBeat * 4f, 0, 2, 1, 0, Loc.Instance["SidFontShowClimax"]));
                spans.Add(new(t, t + climaxBeat * 4f, 1, 2, 1, 0, Loc.Instance["SidFontShowClimax"]));
                spans.Add(new(t, t + climaxBeat * 4f, 2, 1, 1, 1, Loc.Instance["SidFontShowClimax"]));
                for (int i = 0; i < 4; i++)
                {
                    notes.Add(new(t + i * climaxBeat, 0.88f, groundBass[i], 0.94f, Channel: 0, TierIndex: tiLowLongHard));
                    notes.Add(new(t + i * climaxBeat, 0.88f, themeMid[i],   0.88f, Channel: 1, TierIndex: tiMidLongHard));
                    notes.Add(new(t + i * climaxBeat, 0.98f, climaxHigh[i], 0.86f, Channel: 2, TierIndex: tiHighLongMidLeg));
                }
                t += climaxBeat * 4f;

                // 5/6 Soft Sustained Subdominant (F major, 2.15s) -> Dominant G major (1.05s)
                const float softSustGate = 2.15f;
                spans.Add(new(t, t + softSustGate, 0, 0, 2, 0, Loc.Instance["SidFontShowCadence"]));
                spans.Add(new(t, t + softSustGate, 1, 0, 2, 0, Loc.Instance["SidFontShowCadence"]));
                spans.Add(new(t, t + softSustGate, 2, 0, 2, 0, Loc.Instance["SidFontShowCadence"]));
                notes.Add(new(t, softSustGate, 41, 0.48f, Channel: 0, TierIndex: tiLowSustSoft));
                notes.Add(new(t, softSustGate, 57, 0.46f, Channel: 1, TierIndex: tiMidSustSoft));
                notes.Add(new(t, softSustGate, 77, 0.50f, Channel: 2, TierIndex: tiHighSustSoft));
                t += softSustGate + 0.08f;

                // Dominant G major leading into final C major
                const float domGate = 1.02f;
                spans.Add(new(t, t + domGate, 0, 2, 1, 0, Loc.Instance["SidFontShowDom"]));
                spans.Add(new(t, t + domGate, 1, 2, 1, 0, Loc.Instance["SidFontShowDom"]));
                spans.Add(new(t, t + domGate, 2, 1, 1, 1, Loc.Instance["SidFontShowDom"]));
                notes.Add(new(t, domGate, 43, 0.90f, Channel: 0, TierIndex: tiLowLongHard));
                notes.Add(new(t, domGate, 62, 0.88f, Channel: 1, TierIndex: tiMidLongHard));
                notes.Add(new(t, domGate, 79, 0.90f, Channel: 2, TierIndex: tiHighLongMidLeg));
                t += domGate + 0.06f;

                // 6/6 Finale: Grand C major sustained chord across all 3 registers (2.50s)
                const float finaleGate = 2.50f;
                spans.Add(new(t, t + finaleGate, 0, 2, 2, 0, Loc.Instance["SidFontShowFinale"]));
                spans.Add(new(t, t + finaleGate, 1, 2, 2, 0, Loc.Instance["SidFontShowFinale"]));
                spans.Add(new(t, t + finaleGate, 2, 2, 2, 0, Loc.Instance["SidFontShowFinale"]));
                notes.Add(new(t, finaleGate, 48, 0.94f, Channel: 0, TierIndex: tiLowSustHard));
                notes.Add(new(t, finaleGate, 64, 0.92f, Channel: 1, TierIndex: tiMidSustHard));
                notes.Add(new(t, finaleGate, 79, 1.00f, Channel: 2, TierIndex: tiHighSustHard));
                t += finaleGate + 0.50f;
            }

            if (notes.Count == 0 || !ReferenceEquals(SelectedEntry, item))
                return;

            await PlayTierSequenceAsync(tiers, notes, ms);
            if (!ReferenceEquals(SelectedEntry, item))
                return;

            _showcaseSpans = spans;
            _showcaseTotalSec = t;
            _showcaseClock.Restart();

            _showcaseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _showcaseTimer.Tick -= OnShowcaseTick;
            _showcaseTimer.Tick += OnShowcaseTick;
            _showcaseTimer.Start();
            OnShowcaseTick(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    private void OnShowcaseTick(object? sender, EventArgs e)
    {
        float sec = (float)_showcaseClock.Elapsed.TotalSeconds;
        if (sec >= _showcaseTotalSec)
        {
            ClearShowcaseHighlight();
            return;
        }

        string activeLabel = "";
        foreach (var cell in SamplerMatrixCells)
        {
            foreach (var q in cell.Quads)
            {
                bool hit = false;
                foreach (var sp in _showcaseSpans)
                {
                    if (sec >= sp.StartSec && sec <= sp.EndSec)
                    {
                        if (activeLabel.Length == 0)
                            activeLabel = sp.Label;
                        if (q.RegisterIndex == sp.RegIdx && q.VelocityIndex == sp.VelIdx
                            && q.DurationIndex == sp.DurIdx && q.ArticulationIndex == sp.ArtIdx)
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (q.IsPlayingCell != hit)
                    q.IsPlayingCell = hit;
            }
        }
        foreach (var opt in AvailableSpeedVariants)
        {
            bool playing = _speedCompareSpans.Any(s => s.Multispeed == opt.Multispeed && sec >= s.StartSec && sec <= s.EndSec);
            if (opt.IsPlaying != playing)
                opt.IsPlaying = playing;
        }

        ShowcaseStatusText = activeLabel;
    }

    private void ClearShowcaseHighlight()
    {
        _speedCompareCts?.Cancel();
        _speedCompareCts = null;
        _showcaseTimer?.Stop();
        _showcaseClock.Reset();
        _showcaseSpans.Clear();
        _speedCompareSpans.Clear();
        ShowcaseStatusText = "";
        foreach (var opt in AvailableSpeedVariants)
            if (opt.IsPlaying)
                opt.IsPlaying = false;
        foreach (var cell in SamplerMatrixCells)
            foreach (var q in cell.Quads)
                if (q.IsPlayingCell)
                    q.IsPlayingCell = false;
    }

    public void QuickSwitchAndAudition(string tierKind)
    {
        SelectTierCard(tierKind);
        AuditionSingleNote();
    }

    public void StopAudition()
    {
        ClearShowcaseHighlight();
        PreviewAudioService.Stop();
        _audition.Stop();
    }
}
