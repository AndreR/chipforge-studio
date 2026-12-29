use crate::diagnostics::capture::{DiagSidBundle, DiagTickSnapshot};
use crate::diagnostics::events::{
    merge_defect_events, FactorCode, FaultDomain, NativeDefectSpan, NativeWavHygieneReport,
    RawDefectHit, Severity,
};
use crate::diagnostics::ffi::{
    NativeTickAttribution, DIAG_ATTR_FLAG_COMBO_DRUM, DIAG_ATTR_FLAG_INLINE_ARP,
};
use crate::diagnostics::lufs::compute_signal_hygiene;
use crate::diagnostics::psycho::{analyze_psycho, plomp_levelt_pair, PsychoGrid, MAX_PEAKS_PER_FRAME};
use crate::sid_model::SID_ATT_MS_TBL;
use rayon::prelude::*;

pub(crate) const HYSTERESIS_GAP_MS: f64 = 60.0;

pub(crate) fn min_dur_ms_for(code: FactorCode) -> f64 {
    match code {
        FactorCode::PitchDetune => 60.0,
        FactorCode::VibratoDrift => 120.0,
        FactorCode::RoughModulation => 150.0,
        FactorCode::DissonantClashIntra => 100.0,
        FactorCode::DissonantClashInter => 100.0,
        FactorCode::HarshSharpness => 250.0,
        FactorCode::ResonanceSpike => 200.0,
        FactorCode::IntrusiveDominance => 2000.0,
        FactorCode::ClickGlitch => 0.0,
        FactorCode::SustainChop => 0.0,
        FactorCode::Filter6581Collapse => 80.0,
        FactorCode::Filter6581Imd => 100.0,
        FactorCode::Filter6581CornerRisk => 100.0,
        FactorCode::AdsrMissedAttack => 0.0,
        FactorCode::OctaveOrArpError => 100.0,
        FactorCode::EnvelopeMismatch => 100.0,
        FactorCode::TimbreClash => 180.0,
        FactorCode::MaskedInMix => 180.0,
        FactorCode::OverpoweringInMix => 250.0,
        FactorCode::SalienceNoteDrop => 80.0,
        FactorCode::StereoPhaseCancel => 200.0,
        FactorCode::FilterLeakOrJump => 0.0,
        FactorCode::IllegalModulation => 50.0,
        FactorCode::HardCutRelease => 0.0,
        FactorCode::Unknown => 0.0,
    }
}

pub(crate) fn find_tick_snapshot(
    snapshots: &[DiagTickSnapshot],
    frame: usize,
) -> Option<&DiagTickSnapshot> {
    if snapshots.is_empty() {
        return None;
    }
    let idx = snapshots.partition_point(|s| s.end_frame <= frame);
    snapshots.get(idx).or_else(|| snapshots.last())
}

pub(crate) fn voice_regs(snap: Option<&DiagTickSnapshot>, voice_idx: usize) -> ([u8; 7], [u8; 4], i32) {
    let Some(s) = snap else {
        return ([0; 7], [0; 4], -1);
    };
    let c = (voice_idx / 3).min(2);
    let v = voice_idx % 3;
    let base = v * 7;
    let mut vr = [0u8; 7];
    vr.copy_from_slice(&s.chip_regs[c][base..base + 7]);
    let mut fr = [0u8; 4];
    fr.copy_from_slice(&s.chip_regs[c][21..25]);
    (vr, fr, s.row_idx as i32)
}

fn is_silent_modulator(snap: &DiagTickSnapshot, voice_idx: usize, raw_pre_rms: f32) -> bool {
    let c = (voice_idx / 3).min(2);
    let v = voice_idx % 3;
    let regs = &snap.chip_regs[c];
    let d417 = regs[23];
    let d418 = regs[24];
    let ctrl = regs[v * 7 + 4];
    let ad = regs[v * 7 + 5];
    let sr_reg = regs[v * 7 + 6];

    // Hardware 3 OFF rule: Voice 2 is silent ONLY when $D418 bit 7 is set AND $D417 bit 2 (FILT 3) is clear!
    if v == 2 && (d418 & 0x80) != 0 && (d417 & 0x04) == 0 {
        return true;
    }

    // RingMod / HardSync silent modulator feeding neighbor (v + 1) % 3.
    let next_v = (v + 1) % 3;
    let next_ctrl = regs[next_v * 7 + 4];
    let next_needs_mod = (next_ctrl & 0x02) != 0 || (next_ctrl & 0xB4) == 0x14;
    next_needs_mod && ((ctrl & 0x01) == 0 || (ad == 0 && sr_reg == 0) || raw_pre_rms < 1e-4)
}

/// Computes optional automatic global concert-pitch tuning offset in `.wav` mode.
/// Strictly requires >= 5 distinct pitch classes sharing a tight uniform offset (`std < 5 ct`, within `±35 ct`)
/// so a single detuned note test WAV never self-cancels to 0 cents!
fn maybe_global_tuning_offset_cents(grid: &PsychoGrid, active_mask: &[bool]) -> f32 {
    let mut class_offsets: [Vec<f32>; 12] = std::array::from_fn(|_| Vec::new());
    for (t, p) in grid.pitch.iter().enumerate() {
        if !active_mask[t] || grid.is_valid_arpeggio[t] || grid.spectral_flatness[t] > 0.35 {
            continue;
        }
        if p.confidence > 0.72 && p.f0_hz >= 65.0 && p.f0_hz <= 2500.0 {
            let midi_f = 69.0 + 12.0 * (p.f0_hz / 440.0).log2();
            let nearest = midi_f.round();
            let offset_ct = (midi_f - nearest) * 100.0;
            if offset_ct.abs() <= 35.0 {
                let pc = ((nearest as i32).rem_euclid(12)) as usize;
                class_offsets[pc].push(offset_ct);
            }
        }
    }

    let mut per_class_med = Vec::new();
    for offsets in &mut class_offsets {
        if offsets.len() >= 3 {
            offsets.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
            per_class_med.push(offsets[offsets.len() / 2]);
        }
    }
    if per_class_med.len() < 5 {
        return 0.0;
    }
    let mean = per_class_med.iter().sum::<f32>() / (per_class_med.len() as f32);
    let var = per_class_med
        .iter()
        .map(|v| (v - mean) * (v - mean))
        .sum::<f32>()
        / (per_class_med.len() as f32);
    if var.sqrt() < 5.0 {
        mean
    } else {
        0.0
    }
}

#[derive(Clone, Copy)]
struct VoiceScanTarget {
    target_voice: i8,
    chip_idx: i8,
    domain: FaultDomain,
}

struct PitchScanCallbacks<FSkip, FMidi, FRegs> {
    skip_frame: FSkip,
    target_midi_at: FMidi,
    regs_at: FRegs,
}

struct SpectralScanCallbacks<FArp, FPerc, FBound, FRegs> {
    is_arp_frame: FArp,
    is_perc_frame: FPerc,
    is_boundary_frame: FBound,
    regs_at: FRegs,
}

fn scan_pitch_and_vibrato<FSkip, FMidi, FRegs>(
    grid: &PsychoGrid,
    active_mask: &[bool],
    target: VoiceScanTarget,
    tuning_offset_cents: f32,
    cb: PitchScanCallbacks<FSkip, FMidi, FRegs>,
    hits: &mut Vec<RawDefectHit>,
) where
    FSkip: Fn(usize) -> bool,
    FMidi: Fn(usize) -> Option<i32>,
    FRegs: Fn(usize) -> ([u8; 7], [u8; 4], i32),
{
    let VoiceScanTarget {
        target_voice,
        chip_idx,
        domain,
    } = target;
    let PitchScanCallbacks {
        skip_frame,
        target_midi_at,
        regs_at,
    } = cb;
    let n = grid.num_frames;
    if n < 6 {
        return;
    }

    // Build signed cents offset trajectory per frame, masking unpitched percussion & arpeggios.
    let mut cents = vec![f32::NAN; n];
    for t in 0..n {
        if !active_mask[t] || grid.is_valid_arpeggio[t] || skip_frame(t) {
            continue;
        }
        if grid.spectral_flatness[t] > 0.35 {
            continue;
        }
        let p = grid.pitch[t];
        if p.confidence < 0.65 || p.f0_hz < 55.0 || p.f0_hz > 4000.0 {
            continue;
        }
        let c_off = if let Some(midi_note) = target_midi_at(t) {
            let ref_hz = 440.0 * 2.0_f32.powf((midi_note as f32 - 69.0) / 12.0);
            1200.0 * (p.f0_hz / ref_hz).log2()
        } else {
            let midi_f = 69.0 + 12.0 * (p.f0_hz / 440.0).log2();
            (midi_f - midi_f.round()) * 100.0 - tuning_offset_cents
        };
        if c_off.abs() <= 85.0 {
            cents[t] = c_off;
        }
    }

    // Skip ~25 ms right after sharp onset flux peaks (attack transient settling in WAV mode).
    let onset_skip_frames = ((25.0 / grid.hop_ms).round() as usize).max(1);
    let max_flux = grid.onset_flux.iter().copied().fold(0.0_f32, f32::max);
    if max_flux > 1e-4 {
        let mut t = 0usize;
        while t < n {
            if grid.onset_flux[t] > max_flux * 0.45 && (t == 0 || grid.onset_flux[t - 1] <= max_flux * 0.45) {
                for slot in cents.iter_mut().skip(t).take(onset_skip_frames) {
                    *slot = f32::NAN;
                }
                t += onset_skip_frames;
            } else {
                t += 1;
            }
        }
    }

    // Split into contiguous voiced pitch segments and decompose into:
    //  - < 3 Hz static centroid (lowpass moving average ~280 ms, or full segment if shorter)
    //  - 4..10 Hz modulation component (residuals around local centroid)
    let mut seg_start = 0usize;
    while seg_start < n {
        if !cents[seg_start].is_finite() {
            seg_start += 1;
            continue;
        }
        let mut seg_end = seg_start;
        while seg_end < n && cents[seg_end].is_finite() {
            // Break segment on large step jump (> 30 cents between adjacent hops) so sharp detune
            // transitions like 0 ct -> +26 ct localize crisply without smearing!
            if seg_end > seg_start && (cents[seg_end] - cents[seg_end - 1]).abs() > 16.0 {
                break;
            }
            seg_end += 1;
        }
        let seg_len = seg_end - seg_start;
        let seg_ms = seg_len as f64 * grid.hop_ms;
        if seg_ms >= 60.0 {
            let mut mean_ct = 0.0_f32;
            for &c in &cents[seg_start..seg_end] {
                mean_ct += c;
            }
            mean_ct /= seg_len as f32;

            // Detect 4..10 Hz vibrato symmetry vs drift on the segment.
            let mut pos_peak = 0.0_f32;
            let mut neg_peak = 0.0_f32;
            let mut pos_sum = 0.0_f32;
            let mut neg_sum = 0.0_f32;
            let mut pos_cnt = 0usize;
            let mut neg_cnt = 0usize;
            let mut zero_crossings = 0usize;
            let mut prev_dev = cents[seg_start] - mean_ct;
            for &c in &cents[seg_start..seg_end] {
                let dev = c - mean_ct;
                if dev > 0.0 {
                    pos_peak = pos_peak.max(dev);
                    pos_sum += dev;
                    pos_cnt += 1;
                } else if dev < 0.0 {
                    neg_peak = neg_peak.max(-dev);
                    neg_sum += -dev;
                    neg_cnt += 1;
                }
                if (prev_dev <= 0.0 && dev > 0.0) || (prev_dev >= 0.0 && dev < 0.0) {
                    zero_crossings += 1;
                }
                prev_dev = dev;
            }
            let mod_depth = pos_peak.max(neg_peak);
            let mod_freq_hz = (zero_crossings as f64 * 0.5) / (seg_ms * 0.001).max(0.01);
            let is_active_vibrato = mod_depth > 18.0 && (3.5..=10.5).contains(&mod_freq_hz) && seg_ms >= 150.0;

            if is_active_vibrato {
                let pos_avg = if pos_cnt > 0 { pos_sum / (pos_cnt as f32) } else { 0.0 };
                let neg_avg = if neg_cnt > 0 { neg_sum / (neg_cnt as f32) } else { 0.0 };
                let asym = ((pos_avg - neg_avg).abs()) / pos_avg.max(neg_avg).max(1.0);
                // Symmetric 4..10 Hz vibrato (|mean_ct| <= 15 && asym <= 0.45) produces 0 defects!
                if mean_ct.abs() > 15.0 || asym > 0.45 {
                    let sev = if mean_ct.abs() > 28.0 || asym > 0.65 {
                        Severity::High
                    } else {
                        Severity::Med
                    };
                    for t in seg_start..seg_end {
                        let (tr, fr, row) = regs_at(t);
                        hits.push(RawDefectHit {
                            factor_code: FactorCode::VibratoDrift,
                            severity: sev,
                            fault_domain: domain,
                            target_voice,
                            antagonist_voice: -1,
                            chip_idx,
                            start_frame: (t * grid.hop_frames) as u64,
                            end_frame: ((t + 1) * grid.hop_frames) as u64,
                            row_idx: row,
                            value: mean_ct.abs().max(asym * 40.0),
                            threshold: 15.0,
                            freq_lo_hz: grid.pitch[t].f0_hz,
                            freq_hi_hz: grid.pitch[t].f0_hz,
                            target_regs: tr,
                            chip_filter_regs: fr,
                        });
                    }
                }
            } else {
                // Static detune: evaluate per-frame against 18 cents threshold.
                for t in seg_start..seg_end {
                    let c = cents[t];
                    if c.abs() > 18.0 {
                        let sev = if c.abs() > 35.0 {
                            Severity::High
                        } else {
                            Severity::Med
                        };
                        let (tr, fr, row) = regs_at(t);
                        hits.push(RawDefectHit {
                            factor_code: FactorCode::PitchDetune,
                            severity: sev,
                            fault_domain: domain,
                            target_voice,
                            antagonist_voice: -1,
                            chip_idx,
                            start_frame: (t * grid.hop_frames) as u64,
                            end_frame: ((t + 1) * grid.hop_frames) as u64,
                            row_idx: row,
                            value: c,
                            threshold: 18.0,
                            freq_lo_hz: grid.pitch[t].f0_hz,
                            freq_hi_hz: grid.pitch[t].f0_hz,
                            target_regs: tr,
                            chip_filter_regs: fr,
                        });
                    }
                }
            }
        }
        seg_start = seg_end;
    }
}

fn scan_clicks_ungated(
    signal: &[f32],
    sample_rate: u32,
    target: VoiceScanTarget,
    is_quiescent: bool,
    snap_at: impl Fn(usize) -> Option<([u8; 7], [u8; 4], i32)>,
    hits: &mut Vec<RawDefectHit>,
) {
    let VoiceScanTarget {
        target_voice,
        chip_idx,
        domain,
    } = target;
    let n = signal.len();
    if n < 8 {
        return;
    }
    let sr = sample_rate.max(8000) as f64;
    let lookahead = ((0.015 * sr).round() as usize).clamp(32, 1024);
    let cooldown = ((0.025 * sr).round() as usize).max(64);
    let mut last_hit: isize = -(cooldown as isize);

    let thresh = if is_quiescent { 0.012_f32 } else { 0.14_f32 };

    for i in 2..(n - 2) {
        if (i as isize) - last_hit < cooldown as isize {
            continue;
        }
        let d2 = (signal[i] - 2.0 * signal[i - 1] + signal[i - 2]).abs();
        if d2 <= thresh {
            continue;
        }

        // Ignore genuine broadband noise drum transients (sustained RMS energy after spike)
        // when scanning master/voice audio, but NEVER ignore pure quiescent $D417/$D418 pops!
        if !is_quiescent && i + lookahead < n {
            let mut pre_sq = 0.0_f32;
            let pre_s = i.saturating_sub(lookahead / 2);
            for &s in &signal[pre_s..i] {
                pre_sq += s * s;
            }
            let mut post_sq = 0.0_f32;
            for &s in &signal[(i + 6)..(i + lookahead)] {
                post_sq += s * s;
            }
            let pre_rms = (pre_sq / ((i - pre_s).max(1) as f32)).sqrt();
            let post_rms = (post_sq / ((lookahead - 6).max(1) as f32)).sqrt();
            // Broadband drum onset: sustained high post-spike RMS relative to spike height and pre-RMS.
            if post_rms > 0.18 * d2 && post_rms > pre_rms * 2.5 {
                continue;
            }
            // Normal sawtooth/pulse waveform discontinuity: repeated periodic spikes within +/- 25 ms
            // of similar amplitude (fundamental wrap-around).
            let half_p = ((0.020 * sr).round() as usize).min(i);
            let mut neighbor_spikes = 0usize;
            for j in (i - half_p)..(i + half_p).min(n - 2) {
                if j >= 2 && (j as isize - i as isize).abs() > 4 {
                    let dj = (signal[j] - 2.0 * signal[j - 1] + signal[j - 2]).abs();
                    if dj > 0.35 * d2 {
                        neighbor_spikes += 1;
                        if neighbor_spikes >= 2 {
                            break;
                        }
                    }
                }
            }
            if neighbor_spikes >= 2 {
                continue;
            }
        }

        let (tr, fr, row) = snap_at(i).unwrap_or(([0; 7], [0; 4], -1));
        hits.push(RawDefectHit {
            factor_code: FactorCode::ClickGlitch,
            severity: if d2 > thresh * 2.5 {
                Severity::High
            } else {
                Severity::Med
            },
            fault_domain: domain,
            target_voice,
            antagonist_voice: -1,
            chip_idx,
            start_frame: i as u64,
            end_frame: (i + 4).min(n) as u64,
            row_idx: row,
            value: d2,
            threshold: thresh,
            freq_lo_hz: 0.0,
            freq_hi_hz: 0.0,
            target_regs: tr,
            chip_filter_regs: fr,
        });
        last_hit = i as isize;
    }
}

fn scan_spectral_and_roughness<FArp, FPerc, FBound, FRegs>(
    grid: &PsychoGrid,
    active_mask: &[bool],
    target: VoiceScanTarget,
    cb: SpectralScanCallbacks<FArp, FPerc, FBound, FRegs>,
    hits: &mut Vec<RawDefectHit>,
) where
    FArp: Fn(usize) -> bool,
    FPerc: Fn(usize) -> bool,
    FBound: Fn(usize) -> bool,
    FRegs: Fn(usize) -> ([u8; 7], [u8; 4], i32),
{
    let VoiceScanTarget {
        target_voice,
        chip_idx,
        domain,
    } = target;
    let SpectralScanCallbacks {
        is_arp_frame,
        is_perc_frame,
        is_boundary_frame,
        regs_at,
    } = cb;
    let n = grid.num_frames;
    let hop_f = grid.hop_frames as u64;

    for t in 0..n {
        if !active_mask[t] || is_perc_frame(t) {
            continue;
        }
        let is_arp = grid.is_valid_arpeggio[t] || is_arp_frame(t);
        let (tr, fr, row) = regs_at(t);
        let sf = (t as u64) * hop_f;
        let ef = sf + hop_f;

        // Roughness (suppressed on VALID_CHIP_ARPEGGIO, unpitched drums, and physical gate-transition
        // onset/release transients so rapid pure-wave staccato retriggers are not mistaken for beating).
        if !is_arp && grid.roughness_asper[t] > 0.48 && !is_boundary_frame(t) {
            let sev = if grid.roughness_asper[t] > 0.85 {
                Severity::High
            } else {
                Severity::Med
            };
            hits.push(RawDefectHit {
                factor_code: FactorCode::RoughModulation,
                severity: sev,
                fault_domain: domain,
                target_voice,
                antagonist_voice: -1,
                chip_idx,
                start_frame: sf,
                end_frame: ef,
                row_idx: row,
                value: grid.roughness_asper[t],
                threshold: 0.48,
                freq_lo_hz: grid.pitch[t].f0_hz,
                freq_hi_hz: grid.pitch[t].f0_hz,
                target_regs: tr,
                chip_filter_regs: fr,
            });
        }

        // DIN 45692 / Aures Sharpness (> 2.40 acum)
        if grid.sharpness_acum[t] > 2.40 {
            let pk_hz = if grid.harsh_band_hz[t] > 0.0 {
                grid.harsh_band_hz[t]
            } else {
                3300.0
            };
            let sev = if grid.sharpness_acum[t] > 2.85 {
                Severity::High
            } else {
                Severity::Med
            };
            hits.push(RawDefectHit {
                factor_code: FactorCode::HarshSharpness,
                severity: sev,
                fault_domain: domain,
                target_voice,
                antagonist_voice: -1,
                chip_idx,
                start_frame: sf,
                end_frame: ef,
                row_idx: row,
                value: grid.sharpness_acum[t],
                threshold: 2.40,
                freq_lo_hz: (pk_hz * 0.72).max(1500.0),
                freq_hi_hz: (pk_hz * 1.28).min(12_000.0),
                target_regs: tr,
                chip_filter_regs: fr,
            });
        }

        // ECMA-418-2 style ERB prominence spike (> 10.5 dB over neighbors b±2)
        // Require non-silent neighbor floor (> -60 dB) so an isolated fundamental line in silence
        // (e.g. a clean 261 Hz sawtooth) is never misreported as a filter resonance spike.
        if let Some((pr_db, hz)) = find_resonance_spike(&grid.erb_db[t], &grid.band_centers_hz) {
            hits.push(RawDefectHit {
                factor_code: FactorCode::ResonanceSpike,
                severity: if pr_db > 16.0 {
                    Severity::High
                } else {
                    Severity::Med
                },
                fault_domain: domain,
                target_voice,
                antagonist_voice: -1,
                chip_idx,
                start_frame: sf,
                end_frame: ef,
                row_idx: row,
                value: pr_db,
                threshold: 10.5,
                freq_lo_hz: hz * 0.85,
                freq_hi_hz: hz * 1.15,
                target_regs: tr,
                chip_filter_regs: fr,
            });
        }
    }

    // Pairwise Plomp-Levelt sensory dissonance every 20 ms hop (single-signal / intra-voice).
    let hop20 = (grid.hop_frames * 2) as u64;
    for (p_idx, peaks) in grid.peaks_20ms.iter().enumerate() {
        let t = p_idx * 2;
        if t >= n || !active_mask[t] || is_perc_frame(t) || grid.is_valid_arpeggio[t] || is_arp_frame(t) {
            continue;
        }
        if grid.spectral_flatness[t] > 0.35 || peaks.len() < 2 {
            continue;
        }
        let mut diss = 0.0_f32;
        let mut f_lo = 0.0_f32;
        let mut f_hi = 0.0_f32;
        let mut max_pair = 0.0_f32;
        for i in 0..peaks.len() {
            for j in (i + 1)..peaks.len() {
                let d = plomp_levelt_pair(
                    peaks[i].freq_hz,
                    peaks[j].freq_hz,
                    peaks[i].amp_sone,
                    peaks[j].amp_sone,
                );
                diss += d;
                if d > max_pair {
                    max_pair = d;
                    f_lo = peaks[i].freq_hz.min(peaks[j].freq_hz);
                    f_hi = peaks[i].freq_hz.max(peaks[j].freq_hz);
                }
            }
        }
        let tot_a: f32 = peaks.iter().map(|p| p.amp_sone).sum::<f32>().max(1.0);
        let norm_diss = diss / tot_a;
        if norm_diss > 0.45 {
            let (tr, fr, row) = regs_at(t);
            hits.push(RawDefectHit {
                factor_code: FactorCode::DissonantClashIntra,
                severity: if norm_diss > 0.72 {
                    Severity::High
                } else {
                    Severity::Med
                },
                fault_domain: domain,
                target_voice,
                antagonist_voice: -1,
                chip_idx,
                start_frame: (t as u64) * grid.hop_frames as u64,
                end_frame: ((t as u64) * grid.hop_frames as u64) + hop20,
                row_idx: row,
                value: norm_diss,
                threshold: 0.45,
                freq_lo_hz: f_lo,
                freq_hi_hz: f_hi,
                target_regs: tr,
                chip_filter_regs: fr,
            });
        }
    }
}

fn find_resonance_spike(
    erb_db: &[f32; crate::diagnostics::psycho::NUM_ERB_BANDS],
    centers_hz: &[f32; crate::diagnostics::psycho::NUM_ERB_BANDS],
) -> Option<(f32, f32)> {
    // Require broadband spectral context (>= 6 ERB bands above -48 dB) so a pure sine/fundamental
    // with Hann window sidelobes is never misclassified as a resonant filter peak.
    let populated_bands = erb_db.iter().filter(|&&v| v > -48.0).count();
    if populated_bands < 6 {
        return None;
    }

    let mut best_pr = 0.0_f32;
    let mut best_hz = 0.0_f32;
    for b in 2..(erb_db.len() - 2) {
        if centers_hz[b] < 500.0 || erb_db[b] < -42.0 {
            continue;
        }
        let nb = [erb_db[b - 2], erb_db[b - 1], erb_db[b + 1], erb_db[b + 2]];
        if nb.iter().any(|&v| v <= -52.0) {
            continue;
        }
        let mean_nb = (nb[0] + nb[1] + nb[2] + nb[3]) * 0.25;
        let pr = erb_db[b] - mean_nb;
        if pr > 10.5 && pr > best_pr {
            best_pr = pr;
            best_hz = centers_hz[b];
        }
    }
    if best_pr > 10.5 {
        Some((best_pr, best_hz))
    } else {
        None
    }
}

/// Analyzes a standalone stereo (or mono-duplicated) WAV buffer with full hygiene + orthogonal detectors.
pub fn analyze_wav_diagnostics(
    left: &[f32],
    right: &[f32],
    sample_rate: u32,
) -> (NativeWavHygieneReport, Vec<NativeDefectSpan>) {
    let n = left.len().min(right.len());
    let sr = sample_rate.clamp(8000, 192_000);
    let mut mono = Vec::with_capacity(n);
    for i in 0..n {
        mono.push(0.5 * (left[i] + right[i]));
    }
    let hyg = compute_signal_hygiene(&left[..n], &right[..n], &mono, sr);
    let hygiene_report = NativeWavHygieneReport {
        sample_rate: sr,
        clipped_samples: hyg.clipped_samples,
        total_frames: n as u64,
        first_active_frame: hyg.first_active_frame as u64,
        last_active_frame: hyg.last_active_frame as u64,
        integrated_lufs: hyg.integrated_lufs,
        true_peak_dbtp: hyg.true_peak_dbtp,
        raw_peak: hyg.raw_peak,
        dc_offset: hyg.dc_offset,
        sub_rumble_db: hyg.sub_rumble_db,
        _pad0: 0,
    };

    if n == 0 {
        return (hygiene_report, Vec::new());
    }

    let grid = analyze_psycho(&mono, sr);
    let peak_rms = grid.frame_rms.iter().copied().fold(0.0_f32, f32::max);
    let active_mask: Vec<bool> = grid
        .frame_rms
        .iter()
        .map(|&r| peak_rms > 1e-5 && r >= peak_rms * 0.04)
        .collect();

    let mut hits = Vec::new();
    let domain = FaultDomain::UnknownExternalWav;

    let target = VoiceScanTarget {
        target_voice: -1,
        chip_idx: -1,
        domain,
    };

    // Domain 3: Ungated click scan on full signal.
    scan_clicks_ungated(&mono, sr, target, false, |_| None, &mut hits);

    // Domain 1: Pitch / Vibrato (strict global tuning guard for >= 5 pitch classes).
    let tuning_off = maybe_global_tuning_offset_cents(&grid, &active_mask);
    scan_pitch_and_vibrato(
        &grid,
        &active_mask,
        target,
        tuning_off,
        PitchScanCallbacks {
            skip_frame: |_| false,
            target_midi_at: |_| None,
            regs_at: |_| ([0; 7], [0; 4], -1),
        },
        &mut hits,
    );

    // Domain 1: Roughness, Sharpness, Resonance, Plomp-Levelt Dissonance.
    scan_spectral_and_roughness(
        &grid,
        &active_mask,
        target,
        SpectralScanCallbacks {
            is_arp_frame: |_| false,
            is_perc_frame: |_| false,
            is_boundary_frame: |_| false,
            regs_at: |_| ([0; 7], [0; 4], -1),
        },
        &mut hits,
    );

    // Domain 1: Intrusive dominance on standalone WAV (single narrowband carrier > 65% of loudness for >= 2s).
    for t in 0..grid.num_frames {
        if !active_mask[t] || grid.total_loudness[t] < 0.5 {
            continue;
        }
        let max_b = grid.specific_loudness[t]
            .iter()
            .copied()
            .fold(0.0_f32, f32::max);
        let sum_b = grid.specific_loudness[t].iter().sum::<f32>().max(1e-6);
        let share = max_b / sum_b;
        if share > 0.65 && grid.spectral_flatness[t] < 0.20 {
            let mut b_idx = 0usize;
            for (b, &val) in grid.specific_loudness[t].iter().enumerate() {
                if val >= max_b {
                    b_idx = b;
                    break;
                }
            }
            let sf = (t * grid.hop_frames) as u64;
            hits.push(RawDefectHit {
                factor_code: FactorCode::IntrusiveDominance,
                severity: Severity::Med,
                fault_domain: domain,
                target_voice: -1,
                antagonist_voice: -1,
                chip_idx: -1,
                start_frame: sf,
                end_frame: sf + (grid.hop_frames as u64),
                row_idx: -1,
                value: share,
                threshold: 0.65,
                freq_lo_hz: grid.band_centers_hz[b_idx] * 0.8,
                freq_hi_hz: grid.band_centers_hz[b_idx] * 1.2,
                target_regs: [0; 7],
                chip_filter_regs: [0; 4],
            });
        }
    }

    let spans = merge_defect_events(hits, sr, HYSTERESIS_GAP_MS, min_dur_ms_for);
    (hygiene_report, spans)
}

#[inline]
fn lookup_sng_attr(
    attrs: &[NativeTickAttribution],
    total_rows: usize,
    voice: usize,
    row_idx: i32,
) -> Option<&NativeTickAttribution> {
    if row_idx < 0 || total_rows == 0 || attrs.is_empty() {
        return None;
    }
    let r = row_idx as usize;
    if r >= total_rows {
        return None;
    }
    attrs.get(voice * total_rows + r)
}

/// Domain 1/3: Scans per-chip quiescent register pops (`quiescent_out`) and filter IMD residuals.
fn scan_chip_quiescent_and_imd(
    sid: &DiagSidBundle,
    hop_frames: usize,
    num_hops: usize,
    hits: &mut Vec<RawDefectHit>,
) {
    let sr = sid.sample_rate;
    let n_frames = sid.total_frames;
    for c_idx in 0..sid.num_sids {
        scan_clicks_ungated(
            &sid.quiescent_out[c_idx],
            sr,
            VoiceScanTarget {
                target_voice: -1,
                chip_idx: c_idx as i8,
                domain: FaultDomain::EngineTimingOrFilter,
            },
            true,
            |f| {
                let s = find_tick_snapshot(&sid.tick_snapshots, f)?;
                let mut fr = [0u8; 4];
                fr.copy_from_slice(&s.chip_regs[c_idx][21..25]);
                Some(([0; 7], fr, s.row_idx as i32))
            },
            hits,
        );

        let imd = &sid.imd_residual[c_idx];
        let chip_y = &sid.chip_out[c_idx];
        for t in 0..num_hops {
            let f0 = t * hop_frames;
            let f1 = (f0 + hop_frames).min(n_frames);
            if f1 <= f0 {
                continue;
            }
            let Some(s) = find_tick_snapshot(&sid.tick_snapshots, f0) else {
                continue;
            };
            let filt_mask = s.chip_regs[c_idx][23] & 0x07;
            if filt_mask.count_ones() < 2 {
                continue;
            }
            let mut sig_sq = 0.0_f64;
            let mut res_sq = 0.0_f64;
            for f in f0..f1 {
                let y = chip_y[f] as f64;
                let r = imd[f] as f64;
                sig_sq += y * y;
                res_sq += r * r;
            }
            let sig_rms = (sig_sq / ((f1 - f0) as f64)).sqrt();
            let res_rms = (res_sq / ((f1 - f0) as f64)).sqrt();
            if sig_rms > 1e-4 {
                let ratio_db = (20.0 * (res_rms / sig_rms).max(1e-6).log10()) as f32;
                if ratio_db > -18.0 {
                    let mut fr = [0u8; 4];
                    fr.copy_from_slice(&s.chip_regs[c_idx][21..25]);
                    hits.push(RawDefectHit {
                        factor_code: FactorCode::Filter6581Imd,
                        severity: if ratio_db > -10.0 {
                            Severity::High
                        } else {
                            Severity::Med
                        },
                        fault_domain: FaultDomain::EngineTimingOrFilter,
                        target_voice: -1,
                        antagonist_voice: -1,
                        chip_idx: c_idx as i8,
                        start_frame: f0 as u64,
                        end_frame: f1 as u64,
                        row_idx: s.row_idx as i32,
                        value: ratio_db,
                        threshold: -18.0,
                        freq_lo_hz: 0.0,
                        freq_hi_hz: 0.0,
                        target_regs: [0; 7],
                        chip_filter_regs: fr,
                    });
                }
            }
        }
    }
}

/// Precomputes physical gate-transition onset/release transient mask (`<= min(20 ms, 25% note_dur)`)
/// per voice so short notes remain covered and consecutive same-pitch retriggers are detected cleanly.
fn build_gate_transient_mask(sid: &DiagSidBundle, grid: &PsychoGrid, voice: usize) -> Vec<bool> {
    let mut is_gate_transient = vec![false; grid.num_frames];
    if sid.tick_snapshots.is_empty() || grid.hop_frames == 0 {
        return is_gate_transient;
    }
    let max_transient_f = ((0.020 * sid.sample_rate as f64).round() as usize).max(1);
    let mark_interval = |mask: &mut [bool], f_start: usize, f_end: usize| {
        let dur_f = f_end.saturating_sub(f_start);
        if dur_f == 0 || mask.is_empty() {
            return;
        }
        let tr_f = max_transient_f.min((dur_f / 4).max(grid.hop_frames));
        let on_lo = f_start / grid.hop_frames;
        let on_hi = ((f_start + tr_f) / grid.hop_frames).min(mask.len() - 1);
        if on_lo <= on_hi {
            for m in &mut mask[on_lo..=on_hi] {
                *m = true;
            }
        }
        let off_lo = f_end.saturating_sub(tr_f) / grid.hop_frames;
        let off_hi = (f_end / grid.hop_frames).min(mask.len() - 1);
        if off_lo <= off_hi {
            for m in &mut mask[off_lo..=off_hi] {
                *m = true;
            }
        }
    };

    let mut prev_gate = false;
    let mut cur_start_f = 0usize;
    let mut prev_end_f = 0usize;
    for snap in &sid.tick_snapshots {
        let (vr, _, _) = voice_regs(Some(snap), voice);
        let gate = (vr[4] & 0x01) != 0;
        if gate && !prev_gate {
            cur_start_f = prev_end_f;
        } else if !gate && prev_gate {
            mark_interval(&mut is_gate_transient, cur_start_f, snap.end_frame);
        }
        prev_gate = gate;
        prev_end_f = snap.end_frame;
    }
    if prev_gate {
        mark_interval(&mut is_gate_transient, cur_start_f, prev_end_f);
    }
    is_gate_transient
}

/// Domain 2: Detects `Filter6581Collapse` when a filter-routed voice collapses from pre to post tap.
fn scan_voice_filter_collapse(
    sid: &DiagSidBundle,
    v: usize,
    hop_frames: usize,
    num_hops: usize,
    hits: &mut Vec<RawDefectHit>,
) {
    let n_frames = sid.total_frames;
    let pre = &sid.sid_pre[v];
    let post = &sid.sid_post_solo[v];
    let chip_idx = (v / 3) as i8;
    let c_idx = (chip_idx.max(0) as usize).min(2);

    for t in 0..num_hops {
        let f0 = t * hop_frames;
        let f1 = (f0 + hop_frames).min(n_frames);
        if f1 <= f0 {
            continue;
        }
        let mut pre_sq = 0.0_f64;
        let mut post_sq = 0.0_f64;
        let mut peak_f = f0;
        let mut max_drop_mag = -1.0_f32;
        for f in f0..f1 {
            let p = pre[f];
            let q = post[f];
            pre_sq += (p as f64) * (p as f64);
            post_sq += (q as f64) * (q as f64);
            let drop_mag = p.abs() - q.abs();
            if drop_mag > max_drop_mag {
                max_drop_mag = drop_mag;
                peak_f = f;
            }
        }
        let pre_rms = (pre_sq / ((f1 - f0) as f64)).sqrt() as f32;
        let post_rms = (post_sq / ((f1 - f0) as f64)).sqrt() as f32;
        if pre_rms < 1e-3 {
            continue;
        }
        let Some(s) = find_tick_snapshot(&sid.tick_snapshots, peak_f) else {
            continue;
        };
        if is_silent_modulator(s, v, pre_rms) || (s.chip_regs[c_idx][23] & (1u8 << (v % 3))) == 0 {
            continue;
        }
        let drop_db = 20.0 * (post_rms.max(1e-7) / pre_rms).log10();
        if drop_db < -22.0 {
            let (vr, fr, row) = voice_regs(Some(s), v);
            hits.push(RawDefectHit {
                factor_code: FactorCode::Filter6581Collapse,
                severity: Severity::High,
                fault_domain: FaultDomain::EngineTimingOrFilter,
                target_voice: v as i8,
                antagonist_voice: -1,
                chip_idx,
                start_frame: f0 as u64,
                end_frame: f1 as u64,
                row_idx: row,
                value: drop_db,
                threshold: -22.0,
                freq_lo_hz: 0.0,
                freq_hi_hz: 0.0,
                target_regs: vr,
                chip_filter_regs: fr,
            });
        }
    }
}

/// Domains 1/2/3: Scans per-tick register transitions for `IllegalModulation`, `HardCutRelease`,
/// `FilterLeakOrJump`, and `AdsrMissedAttack`.
fn scan_voice_tick_events(
    sid: &DiagSidBundle,
    attrs: &[NativeTickAttribution],
    total_rows: usize,
    v: usize,
    hits: &mut Vec<RawDefectHit>,
) {
    const HARD_CUT_FLOOR_DB: f32 = -26.0;
    let hard_cut_floor_rms = 10.0_f32.powf(HARD_CUT_FLOOR_DB / 20.0);
    let sr = sid.sample_rate;
    let n_frames = sid.total_frames;
    let pre = &sid.sid_pre[v];
    let post = &sid.sid_post_solo[v];
    let chip_idx = (v / 3) as i8;
    let inv_norm = if sid.norm_gain > 1e-6 { 1.0 / sid.norm_gain } else { 1.0 };
    let inv_raw_voice = if sid.norm_gain * sid.chip_scale > 1e-6 {
        1.0 / (sid.norm_gain * sid.chip_scale)
    } else {
        1.0
    };

    let mut prev_snap: Option<&DiagTickSnapshot> = None;
    let mut prev_audible_gate = false;
    let mut prev_ctrl = 0u8;
    let mut prev_snap_row: Option<usize> = None;
    let mut prev_sr_reg = 0u8;
    let mut prev_end_frame = 0usize;
    let mut prev_filt_routed = false;
    let mut prev_filt_mode = 0u8;
    let mut prev_filt_cut = 0u8;
    let mut prev_preset_id = 0u16;
    let has_attrs = !attrs.is_empty();

    for s in &sid.tick_snapshots {
        let c = (v / 3).min(2);
        let lv = v % 3;
        let ctrl = s.chip_regs[c][lv * 7 + 4];
        let ad = s.chip_regs[c][lv * 7 + 5];
        let sr_reg = s.chip_regs[c][lv * 7 + 6];
        let d416 = s.chip_regs[c][22];
        let d417 = s.chip_regs[c][23];
        let d418 = s.chip_regs[c][24];
        let filt_mode = d418 & 0x70;
        let filt_routed = (d417 & (1u8 << lv)) != 0 && filt_mode != 0;
        let filt_silenced = (d417 & (1u8 << lv)) != 0 && filt_mode == 0;
        let cur_attr = lookup_sng_attr(attrs, total_rows, v, s.row_idx as i32);
        let cur_preset_id = cur_attr.map_or(0, |a| a.preset_id);
        let is_drum_voice = cur_attr.is_some_and(|a| (a.flags & DIAG_ATTR_FLAG_COMBO_DRUM) != 0)
            || ((ctrl & 0x80) != 0 && (ctrl & 0x70) == 0);
        let audible_gate = (ctrl & 0x01) != 0 && (ctrl & 0xF0) != 0;
        let new_row = prev_snap_row != Some(s.row_idx);
        let is_retrigger = audible_gate && (!prev_audible_gate || (new_row && (ctrl & 0x08) != 0));
        prev_snap_row = Some(s.row_idx);

        // Domain 1: ILLEGAL_MODULATION — RingMod/HardSync with dead/frozen modulator or audible neighbor voice.
        let uses_sync = (ctrl & 0x02) != 0 && (ctrl & 0xF0) != 0;
        let uses_rm = (ctrl & 0xB4) == 0x14;
        if audible_gate && (uses_sync || uses_rm) && !is_silent_modulator(s, v, 1.0) {
            let mod_lv = (lv + 2) % 3;
            let mod_v = c * 3 + mod_lv;
            let mod_freq = (s.chip_regs[c][mod_lv * 7] as u16)
                | ((s.chip_regs[c][mod_lv * 7 + 1] as u16) << 8);
            let mod_ctrl = s.chip_regs[c][mod_lv * 7 + 4];
            let mod_ad = s.chip_regs[c][mod_lv * 7 + 5];
            let mod_sr = s.chip_regs[c][mod_lv * 7 + 6];
            let mod_3off = mod_lv == 2 && (d418 & 0x80) != 0 && (d417 & 0x04) == 0;
            let mod_dead = mod_freq == 0 || (mod_ctrl & 0x08) != 0;
            let mod_pre_rms = if !mod_3off && (mod_ad != 0 || mod_sr != 0) && mod_v < sid.sid_pre.len() {
                let f0 = s.start_frame.min(n_frames);
                let f1 = s.end_frame.min(n_frames);
                if f1 > f0 {
                    let sq: f64 = sid.sid_pre[mod_v][f0..f1]
                        .iter()
                        .map(|&x| {
                            let y = (x * inv_raw_voice) as f64;
                            y * y
                        })
                        .sum();
                    (sq / ((f1 - f0) as f64)).sqrt() as f32
                } else {
                    0.0
                }
            } else {
                0.0
            };
            let mod_neighbor_audible = !mod_3off
                && (mod_ad != 0 || mod_sr != 0)
                && (((mod_ctrl & 0x01) != 0 && (mod_ctrl & 0xF0) != 0)
                    || mod_pre_rms > hard_cut_floor_rms);
            if mod_dead || mod_neighbor_audible {
                let (vr, fr, row) = voice_regs(Some(s), v);
                hits.push(RawDefectHit {
                    factor_code: FactorCode::IllegalModulation,
                    severity: Severity::High,
                    fault_domain: FaultDomain::SidFontPatchDesign,
                    target_voice: v as i8,
                    antagonist_voice: if mod_neighbor_audible { mod_v as i8 } else { -1 },
                    chip_idx,
                    start_frame: s.start_frame as u64,
                    end_frame: s.end_frame.max(s.start_frame + 1) as u64,
                    row_idx: row,
                    value: if mod_dead { 1.0 } else { 2.0 },
                    threshold: 1.0,
                    freq_lo_hz: 0.0,
                    freq_hi_hz: 0.0,
                    target_regs: vr,
                    chip_filter_regs: fr,
                });
            }
        }

        // Domain 1: HARD_CUT_RELEASE — actual gate-off on sustained voice using current `sr_reg`.
        let gate_just_cleared =
            (prev_ctrl & 0x01) != 0 && (prev_ctrl & 0xF0) != 0 && (ctrl & 0x01) == 0;
        let is_hr_wipe = ad == 0 && sr_reg == 0;
        if gate_just_cleared && !is_hr_wipe && (sr_reg & 0x0F) == 0 && ((prev_sr_reg >> 4) & 0x0F) >= 2 {
            let win_start =
                prev_end_frame.saturating_sub(((0.010 * sr as f64).round() as usize).max(32));
            let win_end = prev_end_frame.min(n_frames);
            if win_end > win_start + 8 {
                let mut pre_sq = 0.0_f64;
                let mut post_sq = 0.0_f64;
                for f in win_start..win_end {
                    let yp = (pre[f] * inv_raw_voice) as f64;
                    let yq = (post[f] * inv_raw_voice) as f64;
                    pre_sq += yp * yp;
                    post_sq += yq * yq;
                }
                let inv_len = 1.0 / ((win_end - win_start) as f64);
                let pre_rms = (pre_sq * inv_len).sqrt() as f32;
                let post_rms = (post_sq * inv_len).sqrt() as f32;
                let prev_silent = prev_snap.is_some_and(|ps| is_silent_modulator(ps, v, pre_rms));
                let pre_db = 20.0 * pre_rms.max(1e-7).log10();
                if !prev_silent && pre_rms > hard_cut_floor_rms && post_rms > hard_cut_floor_rms {
                    let excess_db = pre_db - HARD_CUT_FLOOR_DB;
                    let (vr, fr, row) = voice_regs(Some(s), v);
                    hits.push(RawDefectHit {
                        factor_code: FactorCode::HardCutRelease,
                        severity: Severity::Med,
                        fault_domain: FaultDomain::SidFontPatchDesign,
                        target_voice: v as i8,
                        antagonist_voice: -1,
                        chip_idx,
                        start_frame: s.start_frame as u64,
                        end_frame: s.end_frame.max(s.start_frame + 1) as u64,
                        row_idx: row,
                        value: excess_db,
                        threshold: 0.0,
                        freq_lo_hz: 0.0,
                        freq_hi_hz: 0.0,
                        target_regs: vr,
                        chip_filter_regs: fr,
                    });
                }
            }
        }

        // Domain 3: FILTER_LEAK_OR_JUMP — abrupt mid-note filter mode/mute flip or >0.35-octave cutoff jump.
        if prev_audible_gate
            && audible_gate
            && !is_retrigger
            && !is_drum_voice
            && prev_filt_routed
            && !is_silent_modulator(s, v, 1.0)
        {
            let same_inst = if has_attrs {
                prev_preset_id > 0 && prev_preset_id == cur_preset_id
            } else {
                true
            };
            if same_inst && (filt_silenced || filt_routed) {
                let is_6581 = sid.chip_is_6581[c];
                let f_cur = crate::sid_model::gt2_cutoff_byte_to_hz(d416 as f64, is_6581);
                let f_prev = crate::sid_model::gt2_cutoff_byte_to_hz(prev_filt_cut as f64, is_6581);
                let f_lo = f_cur.min(f_prev);
                let f_hi = f_cur.max(f_prev);
                let cut_oct = (f_hi / f_lo.max(1.0)).log2() as f32;
                let mode_changed = filt_routed && filt_mode != prev_filt_mode;
                if filt_silenced || mode_changed || cut_oct > 0.35 {
                    let (vr, fr, row) = voice_regs(Some(s), v);
                    let is_routing_or_mode = filt_silenced || mode_changed;
                    hits.push(RawDefectHit {
                        factor_code: FactorCode::FilterLeakOrJump,
                        severity: if is_routing_or_mode || cut_oct >= 0.75 {
                            Severity::High
                        } else {
                            Severity::Med
                        },
                        fault_domain: FaultDomain::EngineTimingOrFilter,
                        target_voice: v as i8,
                        antagonist_voice: -1,
                        chip_idx,
                        start_frame: s.start_frame as u64,
                        end_frame: s.end_frame.max(s.start_frame + 1) as u64,
                        row_idx: row,
                        value: if filt_silenced {
                            2.0
                        } else if mode_changed {
                            1.0
                        } else {
                            cut_oct
                        },
                        threshold: if is_routing_or_mode { 0.0 } else { 0.35 },
                        freq_lo_hz: f_lo as f32,
                        freq_hi_hz: f_hi as f32,
                        target_regs: vr,
                        chip_filter_regs: fr,
                    });
                }
            }
        }

        if is_retrigger {
            let att_ms = SID_ATT_MS_TBL[((ad >> 4) & 0x0F) as usize];
            let wait_ms = (att_ms + 35.0).min(300.0);
            let check_end =
                (s.start_frame + ((wait_ms * sr as f64) / 1000.0).round() as usize).min(n_frames);
            if check_end > s.start_frame + 16 && !is_silent_modulator(s, v, 1.0) {
                let mut pk = 0.0_f32;
                for &sample in &pre[s.start_frame..check_end] {
                    let a = sample.abs() * inv_norm;
                    if a > pk {
                        pk = a;
                    }
                }
                let pk_db = 20.0 * pk.max(1e-7).log10();
                let stalled = if att_ms >= 1000.0 {
                    let end_80 = (s.start_frame + ((80.0 * sr as f64) / 1000.0).round() as usize)
                        .min(n_frames);
                    let pk_80 = pre[s.start_frame..end_80]
                        .iter()
                        .fold(0.0_f32, |m, &x| m.max(x.abs() * inv_norm));
                    20.0 * pk_80.max(1e-7).log10() < -36.0
                } else {
                    false
                };

                if pk_db < -45.0 || stalled {
                    let (vr, fr, row) = voice_regs(Some(s), v);
                    hits.push(RawDefectHit {
                        factor_code: FactorCode::AdsrMissedAttack,
                        severity: Severity::High,
                        fault_domain: FaultDomain::EngineTimingOrFilter,
                        target_voice: v as i8,
                        antagonist_voice: -1,
                        chip_idx,
                        start_frame: s.start_frame as u64,
                        end_frame: check_end as u64,
                        row_idx: row,
                        value: pk_db,
                        threshold: -45.0,
                        freq_lo_hz: 0.0,
                        freq_hi_hz: 0.0,
                        target_regs: vr,
                        chip_filter_regs: fr,
                    });
                }
            }
        }

        prev_snap = Some(s);
        prev_audible_gate = audible_gate;
        prev_ctrl = ctrl;
        prev_sr_reg = sr_reg;
        prev_end_frame = s.end_frame;
        prev_filt_routed = filt_routed;
        prev_filt_mode = filt_mode;
        prev_filt_cut = d416;
        prev_preset_id = cur_preset_id;
    }
}

/// Domain 1: Scans for > 24 dB sudden mid-gate drops (`SustainChop`).
fn scan_voice_sustain_chop(sid: &DiagSidBundle, v: usize, hits: &mut Vec<RawDefectHit>) {
    let sr = sid.sample_rate;
    let n_frames = sid.total_frames;
    let post = &sid.sid_post_solo[v];
    let chip_idx = (v / 3) as i8;
    let win_4ms = ((0.004 * sr as f64).round() as usize).max(32);

    for f in (win_4ms * 2)..(n_frames.saturating_sub(win_4ms)) {
        if f % (win_4ms / 2).max(1) != 0 {
            continue;
        }
        let Some(s_now) = find_tick_snapshot(&sid.tick_snapshots, f) else {
            continue;
        };
        let Some(s_pre) = find_tick_snapshot(&sid.tick_snapshots, f - win_4ms) else {
            continue;
        };
        let c = (v / 3).min(2);
        let lv = v % 3;
        let gate_now = (s_now.chip_regs[c][lv * 7 + 4] & 0x01) != 0;
        let gate_pre = (s_pre.chip_regs[c][lv * 7 + 4] & 0x01) != 0;
        if !gate_now || !gate_pre {
            continue;
        }
        let pre_rms =
            (post[(f - win_4ms)..f].iter().map(|&x| x * x).sum::<f32>() / (win_4ms as f32)).sqrt();
        let post_rms =
            (post[f..(f + win_4ms)].iter().map(|&x| x * x).sum::<f32>() / (win_4ms as f32)).sqrt();
        if pre_rms > 0.015 {
            let drop_db = 20.0 * (post_rms.max(1e-7) / pre_rms).log10();
            if drop_db < -24.0 {
                let (vr, fr, row) = voice_regs(Some(s_now), v);
                hits.push(RawDefectHit {
                    factor_code: FactorCode::SustainChop,
                    severity: Severity::Med,
                    fault_domain: FaultDomain::EngineTimingOrFilter,
                    target_voice: v as i8,
                    antagonist_voice: -1,
                    chip_idx,
                    start_frame: f as u64,
                    end_frame: (f + win_4ms) as u64,
                    row_idx: row,
                    value: drop_db,
                    threshold: -24.0,
                    freq_lo_hz: 0.0,
                    freq_hi_hz: 0.0,
                    target_regs: vr,
                    chip_filter_regs: fr,
                });
            }
        }
    }
}

/// Evaluates cross-voice Plomp-Levelt sensory dissonance (`DissonantClashInter`) reusing the
/// 20 ms tonal peak lists already extracted by `analyze_psycho`.
fn scan_inter_voice_dissonance(
    sid: &DiagSidBundle,
    voice_grids: &[PsychoGrid],
    voice_active: &[Vec<bool>],
    hop_frames: usize,
    num_hops: usize,
    hits: &mut Vec<RawDefectHit>,
) {
    let n_ch = voice_grids.len();
    let n_frames = sid.total_frames;
    if n_ch < 2 {
        return;
    }
    let hop20 = hop_frames * 2;
    let num_20ms = n_frames.div_ceil(hop20);
    let max_peaks = (MAX_PEAKS_PER_FRAME / 2).min(6);

    for p_idx in 0..num_20ms {
        let t10 = (p_idx * 2).min(num_hops.saturating_sub(1));
        let center = (t10 * hop_frames + hop_frames / 2).min(n_frames.saturating_sub(1));
        let snap = find_tick_snapshot(&sid.tick_snapshots, center);

        let mut voice_peaks: Vec<Vec<(f32, f32)>> = vec![Vec::new(); n_ch];
        for v in 0..n_ch {
            if !voice_active[v].get(t10).copied().unwrap_or(false) {
                continue;
            }
            if let Some(s) = snap {
                let (vr, _, _) = voice_regs(Some(s), v);
                if (vr[4] & 0x80) != 0 && (vr[4] & 0x70) == 0 {
                    continue;
                }
            }
            if voice_grids[v].is_valid_arpeggio.get(t10).copied().unwrap_or(false) {
                continue;
            }
            if let Some(raw_peaks) = voice_grids[v].peaks_20ms.get(p_idx) {
                let mut peaks: Vec<(f32, f32)> = raw_peaks
                    .iter()
                    .filter(|p| (55.0..=5500.0).contains(&p.freq_hz))
                    .take(max_peaks)
                    .map(|p| (p.freq_hz, p.amp_sone))
                    .collect();
                peaks.truncate(max_peaks);
                voice_peaks[v] = peaks;
            }
        }

        for v1 in 0..n_ch {
            if voice_peaks[v1].is_empty() {
                continue;
            }
            for v2 in (v1 + 1)..n_ch {
                if voice_peaks[v2].is_empty() {
                    continue;
                }
                let mut diss = 0.0_f32;
                let mut f_lo = 0.0_f32;
                let mut f_hi = 0.0_f32;
                let mut max_p = 0.0_f32;
                for &(f1, a1) in &voice_peaks[v1] {
                    for &(f2, a2) in &voice_peaks[v2] {
                        let d = plomp_levelt_pair(f1, f2, a1, a2);
                        diss += d;
                        if d > max_p {
                            max_p = d;
                            f_lo = f1.min(f2);
                            f_hi = f1.max(f2);
                        }
                    }
                }
                let a_sum = (0.5
                    * (voice_peaks[v1].iter().map(|p| p.1).sum::<f32>()
                        + voice_peaks[v2].iter().map(|p| p.1).sum::<f32>()))
                .max(1.0);
                let norm_d = diss / a_sum;
                if norm_d > 0.45 {
                    let (vr, fr, row) = voice_regs(snap, v2);
                    hits.push(RawDefectHit {
                        factor_code: FactorCode::DissonantClashInter,
                        severity: if norm_d > 0.72 {
                            Severity::High
                        } else {
                            Severity::Med
                        },
                        fault_domain: FaultDomain::AccompanimentVoiceLeading,
                        target_voice: v1 as i8,
                        antagonist_voice: v2 as i8,
                        chip_idx: (v2 / 3) as i8,
                        start_frame: (p_idx * hop20) as u64,
                        end_frame: ((p_idx + 1) * hop20).min(n_frames) as u64,
                        row_idx: row,
                        value: norm_d,
                        threshold: 0.45,
                        freq_lo_hz: f_lo,
                        freq_hi_hz: f_hi,
                        target_regs: vr,
                        chip_filter_regs: fr,
                    });
                }
            }
        }
    }
}

/// Scans for a single voice exceeding `58%` of total sone loudness when `>= 2` voices are active.
fn scan_intrusive_dominance(
    sid: &DiagSidBundle,
    voice_grids: &[PsychoGrid],
    hop_frames: usize,
    num_hops: usize,
    hits: &mut Vec<RawDefectHit>,
) {
    let n_frames = sid.total_frames;
    for t in 0..num_hops {
        let mut tot = 0.0_f32;
        let mut active_cnt = 0usize;
        let mut dom_v = 0usize;
        let mut dom_l = 0.0_f32;
        for (v, vg) in voice_grids.iter().enumerate() {
            let l = vg.total_loudness.get(t).copied().unwrap_or(0.0);
            if l > 0.25 {
                active_cnt += 1;
            }
            tot += l;
            if l > dom_l {
                dom_l = l;
                dom_v = v;
            }
        }
        if active_cnt >= 2 && tot > 1.0 {
            let share = dom_l / tot;
            if share > 0.58 {
                let f = t * hop_frames;
                let (vr, fr, row) = voice_regs(find_tick_snapshot(&sid.tick_snapshots, f), dom_v);
                hits.push(RawDefectHit {
                    factor_code: FactorCode::IntrusiveDominance,
                    severity: Severity::Med,
                    fault_domain: FaultDomain::VoiceAllocatorPriority,
                    target_voice: dom_v as i8,
                    antagonist_voice: -1,
                    chip_idx: (dom_v / 3) as i8,
                    start_frame: f as u64,
                    end_frame: (f + hop_frames).min(n_frames) as u64,
                    row_idx: row,
                    value: share,
                    threshold: 0.58,
                    freq_lo_hz: voice_grids[dom_v].pitch.get(t).map(|p| p.f0_hz).unwrap_or(0.0),
                    freq_hi_hz: voice_grids[dom_v].pitch.get(t).map(|p| p.f0_hz).unwrap_or(0.0),
                    target_regs: vr,
                    chip_filter_regs: fr,
                });
            }
        }
    }
}

/// Runs all orthogonal detectors on a full multi-tap SID `.sng` capture bundle.
pub fn analyze_sng_diagnostics(
    sid: &DiagSidBundle,
    attrs: &[NativeTickAttribution],
    total_rows: usize,
) -> Vec<NativeDefectSpan> {
    let sr = sid.sample_rate;
    let n_ch = sid.num_sids * 3;
    let n_frames = sid.total_frames;
    if n_frames == 0 || n_ch == 0 {
        return Vec::new();
    }

    let hop_frames = ((0.010 * sr as f64).round() as usize).max(16);
    let num_hops = n_frames.div_ceil(hop_frames);
    let mut hits = Vec::new();

    // 1. Domain 1/3: Ungated click scan on quiescent_out and per-chip IMD residual.
    scan_chip_quiescent_and_imd(sid, hop_frames, num_hops, &mut hits);

    // 2. Per-voice PsychoGrid (computed in parallel via rayon) for voice-local + inter-voice checks.
    let voice_grids: Vec<PsychoGrid> = (0..n_ch)
        .into_par_iter()
        .map(|v| analyze_psycho(&sid.sid_post_solo[v], sr))
        .collect();
    let mut voice_active: Vec<Vec<bool>> = Vec::with_capacity(n_ch);

    for (v, grid) in voice_grids.iter().enumerate() {
        let post = &sid.sid_post_solo[v];
        let peak_rms = grid.frame_rms.iter().copied().fold(0.0_f32, f32::max);
        let active: Vec<bool> = grid
            .frame_rms
            .iter()
            .map(|&r| peak_rms > 1e-4 && r >= peak_rms * 0.04)
            .collect();
        let chip_idx = (v / 3) as i8;
        let voice_target = VoiceScanTarget {
            target_voice: v as i8,
            chip_idx,
            domain: FaultDomain::SidFontPatchDesign,
        };

        scan_pitch_and_vibrato(
            grid,
            &active,
            voice_target,
            0.0,
            PitchScanCallbacks {
                skip_frame: |t| {
                    let f = t * grid.hop_frames + grid.hop_frames / 2;
                    let Some(s) = find_tick_snapshot(&sid.tick_snapshots, f) else {
                        return false;
                    };
                    let (vr, _, row) = voice_regs(Some(s), v);
                    let ctrl = vr[4];
                    if (ctrl & 0x80) != 0 && (ctrl & 0x70) == 0 {
                        return true;
                    }
                    if let Some(a) = lookup_sng_attr(attrs, total_rows, v, row) {
                        if (a.flags & DIAG_ATTR_FLAG_COMBO_DRUM) != 0 {
                            let tick_in_row_ms = s.tick_in_row as f64 * 20.0;
                            let combo_ms = a.combo_drum_ticks as f64 * 20.0;
                            if tick_in_row_ms <= combo_ms {
                                return true;
                            }
                        }
                        if (a.flags & DIAG_ATTR_FLAG_INLINE_ARP) != 0 {
                            return true;
                        }
                    }
                    false
                },
                target_midi_at: |t| {
                    let f = t * grid.hop_frames + grid.hop_frames / 2;
                    let s = find_tick_snapshot(&sid.tick_snapshots, f)?;
                    let a = lookup_sng_attr(attrs, total_rows, v, s.row_idx as i32)?;
                    if a.midi_note >= 0 {
                        Some(a.midi_note as i32)
                    } else {
                        None
                    }
                },
                regs_at: |t| {
                    let f = t * grid.hop_frames + grid.hop_frames / 2;
                    voice_regs(find_tick_snapshot(&sid.tick_snapshots, f), v)
                },
            },
            &mut hits,
        );

        let is_gate_transient = build_gate_transient_mask(sid, grid, v);
        scan_spectral_and_roughness(
            grid,
            &active,
            voice_target,
            SpectralScanCallbacks {
                is_arp_frame: |t| {
                    let f = t * grid.hop_frames + grid.hop_frames / 2;
                    let Some(s) = find_tick_snapshot(&sid.tick_snapshots, f) else {
                        return false;
                    };
                    lookup_sng_attr(attrs, total_rows, v, s.row_idx as i32)
                        .map(|a| (a.flags & DIAG_ATTR_FLAG_INLINE_ARP) != 0)
                        .unwrap_or(false)
                },
                is_perc_frame: |t| {
                    let f = t * grid.hop_frames + grid.hop_frames / 2;
                    let Some(s) = find_tick_snapshot(&sid.tick_snapshots, f) else {
                        return false;
                    };
                    let (vr, _, _) = voice_regs(Some(s), v);
                    (vr[4] & 0x80) != 0 && (vr[4] & 0x70) == 0
                },
                is_boundary_frame: |t| is_gate_transient.get(t).copied().unwrap_or(false),
                regs_at: |t| {
                    let f = t * grid.hop_frames + grid.hop_frames / 2;
                    voice_regs(find_tick_snapshot(&sid.tick_snapshots, f), v)
                },
            },
            &mut hits,
        );

        scan_voice_filter_collapse(sid, v, hop_frames, num_hops, &mut hits);
        scan_voice_tick_events(sid, attrs, total_rows, v, &mut hits);
        scan_voice_sustain_chop(sid, v, &mut hits);

        scan_clicks_ungated(
            post,
            sr,
            voice_target,
            false,
            |f| {
                let s = find_tick_snapshot(&sid.tick_snapshots, f)?;
                let (vr, fr, row) = voice_regs(Some(s), v);
                if (vr[4] & 0x80) != 0 {
                    return None;
                }
                Some((vr, fr, row))
            },
            &mut hits,
        );

        voice_active.push(active);
    }

    // 3. Inter-voice Plomp-Levelt clashes reusing `voice_grids[v].peaks_20ms`.
    scan_inter_voice_dissonance(sid, &voice_grids, &voice_active, hop_frames, num_hops, &mut hits);

    // 4. Inter-voice INTRUSIVE_DOMINANCE (> 58% of total loudness over >= 2.0 s).
    scan_intrusive_dominance(sid, &voice_grids, hop_frames, num_hops, &mut hits);

    merge_defect_events(hits, sr, HYSTERESIS_GAP_MS, min_dur_ms_for)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::audio_player::{NativeTrackerPreviewInst, NativeTrackerPreviewRow, TrackerSongSlices};
    use crate::diagnostics::capture::{capture_sng_bundle, DiagCaptureConfig};
    use crate::resid_fp::BiquadDf2T;

    #[test]
    fn poisoned_isolated_detune_at_2s_to_3s_localizes_cleanly_without_crosstalk() {
        let sr = 48_000_u32;
        let len = sr as usize * 4;
        let mut mono = Vec::with_capacity(len);
        let mut phase = 0.0_f64;
        for i in 0..len {
            let t = i as f64 / sr as f64;
            let f_hz = if (2.0..3.0).contains(&t) {
                440.0 * 2.0_f64.powf(26.0 / 1200.0)
            } else {
                440.0
            };
            phase += std::f64::consts::TAU * f_hz / sr as f64;
            mono.push(0.45 * phase.sin() as f32);
        }

        let (_hyg, spans) = analyze_wav_diagnostics(&mono, &mono, sr);
        let detunes: Vec<_> = spans
            .iter()
            .filter(|s| s.factor_code == FactorCode::PitchDetune as u16)
            .collect();
        assert_eq!(detunes.len(), 1, "Expected exactly 1 PITCH_DETUNE span, got: {spans:?}");
        let start_s = detunes[0].start_frame as f64 / sr as f64;
        let end_s = detunes[0].end_frame as f64 / sr as f64;
        assert!(
            (start_s - 2.0).abs() < 0.08 && (end_s - 3.0).abs() < 0.08,
            "Expected PITCH_DETUNE in [2.00±0.08, 3.00±0.08]s, got [{start_s:.3}, {end_s:.3}]s"
        );
        for forbidden in [
            FactorCode::HarshSharpness,
            FactorCode::RoughModulation,
            FactorCode::DissonantClashIntra,
            FactorCode::DissonantClashInter,
            FactorCode::VibratoDrift,
        ] {
            assert!(
                !spans.iter().any(|s| s.factor_code == forbidden as u16),
                "Unexpected cross-talk defect {forbidden:?} in isolated detune test: {spans:?}"
            );
        }
    }

    #[test]
    fn poisoned_vibrato_6hz_and_arpeggio_50hz_are_clean() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;

        // 1. Symmetric 6 Hz vibrato (±28 cents around 440 Hz)
        let mut vib = Vec::with_capacity(len);
        let mut phase = 0.0_f64;
        for i in 0..len {
            let t = i as f64 / sr as f64;
            let ct = 28.0 * (std::f64::consts::TAU * 6.0 * t).sin();
            let f = 440.0 * 2.0_f64.powf(ct / 1200.0);
            phase += std::f64::consts::TAU * f / sr as f64;
            vib.push(0.45 * phase.sin() as f32);
        }
        let (_h1, vib_spans) = analyze_wav_diagnostics(&vib, &vib, sr);
        for code in [
            FactorCode::PitchDetune,
            FactorCode::VibratoDrift,
            FactorCode::RoughModulation,
        ] {
            assert!(
                !vib_spans.iter().any(|s| s.factor_code == code as u16),
                "Symmetric 6 Hz vibrato must not fire {code:?}, got: {vib_spans:?}"
            );
        }

        // 2. Clean 50 Hz C-major square arpeggio (C4-E4-G4, 20 ms per step)
        let arp_freqs = [261.6256_f64, 329.6276_f64, 391.9954_f64];
        let mut arp = Vec::with_capacity(len);
        let mut p2 = 0.0_f64;
        let step_samples = sr as usize / 50; // 20 ms
        for i in 0..len {
            let f = arp_freqs[(i / step_samples) % 3];
            p2 += f / sr as f64;
            p2 -= p2.floor();
            arp.push(if p2 < 0.5 { 0.35 } else { -0.35 });
        }
        let (_h2, arp_spans) = analyze_wav_diagnostics(&arp, &arp, sr);
        for code in [
            FactorCode::PitchDetune,
            FactorCode::VibratoDrift,
            FactorCode::RoughModulation,
        ] {
            assert!(
                !arp_spans.iter().any(|s| s.factor_code == code as u16),
                "50 Hz C-major arpeggio must not fire {code:?}, got: {arp_spans:?}"
            );
        }
    }

    #[test]
    fn poisoned_critical_band_beating_440_468hz_fails() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;
        let mut mix = Vec::with_capacity(len);
        let mut p1 = 0.0_f64;
        let mut p2 = 0.0_f64;
        for _ in 0..len {
            p1 += 440.0 / sr as f64;
            p1 -= p1.floor();
            p2 += 468.0 / sr as f64;
            p2 -= p2.floor();
            let s1 = (2.0 * p1 - 1.0) as f32;
            let s2 = (2.0 * p2 - 1.0) as f32;
            mix.push(0.25 * (s1 + s2));
        }
        let (_h, spans) = analyze_wav_diagnostics(&mix, &mix, sr);
        let hit = spans.iter().any(|s| {
            s.factor_code == FactorCode::RoughModulation as u16
                || s.factor_code == FactorCode::DissonantClashIntra as u16
        });
        assert!(
            hit,
            "440+468 Hz beating must trigger ROUGH_MODULATION or DISSONANT_CLASH_INTRA, got: {spans:?}"
        );
    }

    #[test]
    fn poisoned_harsh_ear_canal_pulse_vs_lowpass_filtered_pulse() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;
        let mut raw_pulse = Vec::with_capacity(len);
        let mut p = 0.0_f64;
        for _ in 0..len {
            p += 880.0 / sr as f64;
            p -= p.floor();
            // 8% narrow pulse at A5
            raw_pulse.push(if p < 0.08 { 0.45 } else { -0.04 });
        }

        let (_h1, harsh_spans) = analyze_wav_diagnostics(&raw_pulse, &raw_pulse, sr);
        let harsh: Vec<_> = harsh_spans
            .iter()
            .filter(|s| s.factor_code == FactorCode::HarshSharpness as u16)
            .collect();
        assert!(!harsh.is_empty(), "Unfiltered 8% pulse @ A5 must trigger HARSH_SHARPNESS, got: {harsh_spans:?}");
        assert!(harsh[0].peak_value > 2.40, "Expected sharpness > 2.40 acum, got {}", harsh[0].peak_value);

        // Lowpass-filtered version (fc = 1400 Hz, 4th-order Butterworth) must NOT trigger HARSH_SHARPNESS.
        let mut bq1 = BiquadDf2T::lowpass(1400.0, sr as f64, 0.5411961);
        let mut bq2 = BiquadDf2T::lowpass(1400.0, sr as f64, 1.3065630);
        let filtered: Vec<f32> = raw_pulse
            .iter()
            .map(|&s| bq2.process(bq1.process(s)))
            .collect();
        let (_h2, filt_spans) = analyze_wav_diagnostics(&filtered, &filtered, sr);
        assert!(
            !filt_spans.iter().any(|s| s.factor_code == FactorCode::HarshSharpness as u16),
            "Lowpass-filtered pulse (< 1.8 kHz) must have 0 HARSH_SHARPNESS, got: {filt_spans:?}"
        );
    }

    #[test]
    fn poisoned_inter_voice_minor_second_clash_sng() {
        let total_rows = 25usize; // 25 * 0.12s = 3.0s
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let wt_l = [0x21_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let mut rows = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        // V0 plays C4 (0x60 + 48) for 0.0..3.0s
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        // V1 enters on C#4 (0x60 + 49) during rows 12..17 (1.44..2.04s)
        rows[total_rows + 12] = NativeTrackerPreviewRow { note: 0x60 + 49, inst: 1, cmd: 0, data: 0 };
        rows[total_rows + 17] = NativeTrackerPreviewRow { note: 0xBE, inst: 0, cmd: 0, data: 0 };

        let sid = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows,
                insts: &insts,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();

        let spans = analyze_sng_diagnostics(&sid, &[], total_rows);
        let clashes: Vec<_> = spans
            .iter()
            .filter(|s| s.factor_code == FactorCode::DissonantClashInter as u16)
            .collect();
        assert!(!clashes.is_empty(), "Expected DISSONANT_CLASH_INTER for C4 vs C#4, got: {spans:?}");
        assert_eq!(clashes[0].target_voice, 0);
        assert_eq!(clashes[0].antagonist_voice, 1);
        let s_sec = clashes[0].start_frame as f64 / sid.sample_rate as f64;
        let e_sec = clashes[0].end_frame as f64 / sid.sample_rate as f64;
        assert!(
            s_sec >= 1.30 && e_sec <= 2.30,
            "Expected clash localized near [1.44..2.04]s, got [{s_sec:.2}..{e_sec:.2}]s"
        );
    }

    #[test]
    fn poisoned_6581_collapse_vs_silent_3off_modulator_and_adsr_missed_attack() {
        let total_rows = 10usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let wt_l = [0x21_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];

        // 1. MOS 6581 HP filter collapse on V0
        let ft_l = [0xC0_u8, 0x00, 0xFF];
        let ft_r = [0x01_u8, 0xFF, 0x00];
        let insts_hp = [NativeTrackerPreviewInst {
            ad: 0x08, sr: 0xF0, gate_timer: 0x02, first_wave: 0x09,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 1, pt_ptr: 0, ft_ptr: 1, st_ptr: 0,
        }];
        let mut rows_hp = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        rows_hp[0] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 1, cmd: 0, data: 0 };

        let sid_hp = capture_sng_bundle(
            &TrackerSongSlices {
                chip_is_6581: [true, false, false],
                total_rows,
                row_times: &row_times,
                rows: &rows_hp,
                insts: &insts_hp,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ft_l: &ft_l,
                ft_r: &ft_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_hp = analyze_sng_diagnostics(&sid_hp, &[], total_rows);
        assert!(
            spans_hp.iter().any(|s| s.factor_code == FactorCode::Filter6581Collapse as u16 && s.target_voice == 0),
            "6581 closed HP filter must fire FILTER_6581_COLLAPSE on V0, got: {spans_hp:?}"
        );

        // 2. Silent RingMod modulator on V2 driving V0 (3 OFF semantics / SR=0) -> 0 collapse & 0 missed attack on V2!
        let wt_rm_l = [0x15_u8, 0xFF]; // TRI + RM + Gate
        let wt_rm_r = [0x00_u8, 0x00];
        let insts_rm = [
            NativeTrackerPreviewInst {
                ad: 0x08, sr: 0xF0, gate_timer: 0x02, first_wave: 0x09,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0x00, gate_timer: 0x02, first_wave: 0x10, // silent modulator
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];
        let mut rows_rm = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        rows_rm[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows_rm[2 * total_rows] = NativeTrackerPreviewRow { note: 0x60 + 40, inst: 2, cmd: 0, data: 0 };
        let sid_rm = capture_sng_bundle(
            &TrackerSongSlices {
                chip_is_6581: [true, false, false],
                total_rows,
                row_times: &row_times,
                rows: &rows_rm,
                insts: &insts_rm,
                wt_l: &wt_rm_l,
                wt_r: &wt_rm_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_rm = analyze_sng_diagnostics(&sid_rm, &[], total_rows);
        assert!(
            !spans_rm.iter().any(|s| s.target_voice == 2 && (s.factor_code == FactorCode::Filter6581Collapse as u16 || s.factor_code == FactorCode::AdsrMissedAttack as u16)),
            "Silent modulator V2 must NOT fire FILTER_6581_COLLAPSE or ADSR_MISSED_ATTACK, got: {spans_rm:?}"
        );

        // 3. ADSR_MISSED_ATTACK: voice gated with AD=0x00, SR=0x00 (instant zero decay/sustain -> stays < -45 dBFS)
        let insts_dead = [NativeTrackerPreviewInst {
            ad: 0xF0, sr: 0x00, gate_timer: 0x02, first_wave: 0x09,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows_dead = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        rows_dead[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        let sid_dead = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_dead,
                insts: &insts_dead,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_dead = analyze_sng_diagnostics(&sid_dead, &[], total_rows);
        assert!(
            spans_dead.iter().any(|s| s.factor_code == FactorCode::AdsrMissedAttack as u16 && s.target_voice == 0),
            "Stalled attack (AD=0xF0, SR=0x00) must fire ADSR_MISSED_ATTACK, got: {spans_dead:?}"
        );

        // 4. Unfiltered voice (D417 bit 0 clear) must NOT fire FILTER_6581_COLLAPSE.
        let insts_nofilt = [NativeTrackerPreviewInst {
            ad: 0x08, sr: 0xF0, gate_timer: 0x02, first_wave: 0x09,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let sid_nofilt = capture_sng_bundle(
            &TrackerSongSlices {
                chip_is_6581: [true, false, false],
                total_rows,
                row_times: &row_times,
                rows: &rows_hp,
                insts: &insts_nofilt,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_nofilt = analyze_sng_diagnostics(&sid_nofilt, &[], total_rows);
        assert!(
            !spans_nofilt.iter().any(|s| s.factor_code == FactorCode::Filter6581Collapse as u16 && s.target_voice == 0),
            "Unfiltered voice (D417 bit 0 = 0) must NOT fire FILTER_6581_COLLAPSE, got: {spans_nofilt:?}"
        );
    }

    #[test]
    fn clean_98hz_pulse_and_saw_low_roughness_while_gate_strobe_triggers() {
        let sr = 48_000_u32;
        let len = sr as usize * 2;

        // 1. Clean steady 98 Hz 25%-duty pulse bass -> must stay well below 0.48 asper.
        let mut pulse98 = Vec::with_capacity(len);
        let mut p = 0.0_f64;
        for _ in 0..len {
            p += 98.0 / sr as f64;
            p -= p.floor();
            pulse98.push(if p < 0.25 { 0.42 } else { -0.14 });
        }
        let g_pulse = analyze_psycho(&pulse98, sr);
        let max_r_pulse = g_pulse.roughness_asper.iter().copied().fold(0.0_f32, f32::max);
        assert!(
            max_r_pulse < 0.20,
            "Clean steady 98 Hz pulse must stay well below 0.48 asper, got max {max_r_pulse:.3}"
        );

        // 2. Clean steady 98 Hz sawtooth bass -> must stay well below 0.48 asper.
        let mut saw98 = Vec::with_capacity(len);
        let mut ps = 0.0_f64;
        for _ in 0..len {
            ps += 98.0 / sr as f64;
            ps -= ps.floor();
            saw98.push((0.40 * (2.0 * ps - 1.0)) as f32);
        }
        let g_saw = analyze_psycho(&saw98, sr);
        let max_r_saw = g_saw.roughness_asper.iter().copied().fold(0.0_f32, f32::max);
        assert!(
            max_r_saw < 0.20,
            "Clean steady 98 Hz sawtooth must stay well below 0.48 asper, got max {max_r_saw:.3}"
        );

        // 3. ~25 Hz gate-strobed 440 Hz tone (ctrl=21<->20) -> MUST trigger > 0.48 asper.
        let mut strobe440 = Vec::with_capacity(len);
        let mut pg = 0.0_f64;
        let mut pa = 0.0_f64;
        for _ in 0..len {
            pa += 440.0 / sr as f64;
            pa -= pa.floor();
            pg += 25.0 / sr as f64;
            pg -= pg.floor();
            let gate = if pg < 0.5 { 1.0_f32 } else { 0.0_f32 };
            strobe440.push(gate * if pa < 0.5 { 0.40 } else { -0.40 });
        }
        let g_strobe = analyze_psycho(&strobe440, sr);
        let max_r_strobe = g_strobe.roughness_asper.iter().copied().fold(0.0_f32, f32::max);
        assert!(
            max_r_strobe > 0.48,
            "25 Hz gate-strobed 440 Hz tone must trigger > 0.48 asper, got max {max_r_strobe:.3}"
        );

        // 4. ~25 Hz gate-strobed 98 Hz pulse -> MUST also trigger > 0.48 asper.
        let mut strobe98 = Vec::with_capacity(len);
        let mut pg2 = 0.0_f64;
        let mut p98 = 0.0_f64;
        for _ in 0..len {
            p98 += 98.0 / sr as f64;
            p98 -= p98.floor();
            pg2 += 25.0 / sr as f64;
            pg2 -= pg2.floor();
            let gate = if pg2 < 0.5 { 1.0_f32 } else { 0.0_f32 };
            strobe98.push(gate * if p98 < 0.25 { 0.42 } else { -0.14 });
        }
        let g_strobe98 = analyze_psycho(&strobe98, sr);
        let max_r_strobe98 = g_strobe98.roughness_asper.iter().copied().fold(0.0_f32, f32::max);
        assert!(
            max_r_strobe98 > 0.48,
            "25 Hz gate-strobed 98 Hz pulse must trigger > 0.48 asper, got max {max_r_strobe98:.3}"
        );
    }

    #[test]
    fn filter_jump_illegal_mod_and_hard_cut_release_fire_precisely() {
        let total_rows = 12usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|i| i as f64 * 0.08).collect();
        let wt_l = [0x41_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];

        // 1a. FILTER_LEAK_OR_JUMP (8580): mid-note $D416 jump 0x0A -> 0x04 (> 1 octave) fires with real cut_oct & thr=0.35.
        let ft_l = [0x90_u8, 0x00, 0xFF, 0x90, 0x00, 0xFF];
        let ft_r = [0x31_u8, 0x0A, 0x00, 0x31, 0x04, 0x00];
        let insts_fj = [NativeTrackerPreviewInst {
            ad: 0x08, sr: 0xF5, gate_timer: 0x02, first_wave: 0x09,
            vib_delay: 0, is_per_note_filter: 1, _pad: 0,
            wt_ptr: 1, pt_ptr: 0, ft_ptr: 1, st_ptr: 0,
        }];
        let mut rows_fj = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        rows_fj[0] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 1, cmd: 0, data: 0 };
        rows_fj[3] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0A, data: 4 };
        let sid_fj = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_fj,
                insts: &insts_fj,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ft_l: &ft_l,
                ft_r: &ft_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_fj = analyze_sng_diagnostics(&sid_fj, &[], total_rows);
        let fj_hit = spans_fj.iter().find(|s| s.factor_code == FactorCode::FilterLeakOrJump as u16 && s.target_voice == 0)
            .expect("Mid-note $D416 jump 0x0A -> 0x04 must fire FILTER_LEAK_OR_JUMP");
        assert!((fj_hit.threshold_value - 0.35).abs() < 1e-4, "cutoff jump must keep threshold 0.35, got {}", fj_hit.threshold_value);
        assert!(fj_hit.peak_value > 0.75, "0x0A->0x04 8580 cutoff jump must exceed 0.75 oct, got {}", fj_hit.peak_value);
        assert_eq!(fj_hit.severity, Severity::High as u8);
        assert_eq!(fj_hit.start_row, 3);

        // 1b. FILTER_LEAK_OR_JUMP (6581 physics): 0x00 -> 0x01 (~220->221 Hz) does NOT fire, 0x60 -> 0x70 (510->826 Hz, ~0.70 oct) DOES fire.
        let ft_6581_small_r = [0x31_u8, 0x00, 0x00, 0x31, 0x01, 0x00];
        let sid_6581_small = capture_sng_bundle(
            &TrackerSongSlices {
                chip_is_6581: [true, false, false],
                total_rows,
                row_times: &row_times,
                rows: &rows_fj,
                insts: &insts_fj,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ft_l: &ft_l,
                ft_r: &ft_6581_small_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_6581_small = analyze_sng_diagnostics(&sid_6581_small, &[], total_rows);
        assert!(
            !spans_6581_small.iter().any(|s| s.factor_code == FactorCode::FilterLeakOrJump as u16),
            "6581 0x00 -> 0x01 (~1 Hz) must NOT fire FILTER_LEAK_OR_JUMP, got: {spans_6581_small:?}"
        );

        let ft_6581_big_r = [0x31_u8, 0x60, 0x00, 0x31, 0x70, 0x00];
        let sid_6581_big = capture_sng_bundle(
            &TrackerSongSlices {
                chip_is_6581: [true, false, false],
                total_rows,
                row_times: &row_times,
                rows: &rows_fj,
                insts: &insts_fj,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ft_l: &ft_l,
                ft_r: &ft_6581_big_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_6581_big = analyze_sng_diagnostics(&sid_6581_big, &[], total_rows);
        let b6581_hit = spans_6581_big.iter().find(|s| s.factor_code == FactorCode::FilterLeakOrJump as u16)
            .expect("6581 0x60 -> 0x70 (510->826 Hz, ~0.70 oct) must fire FILTER_LEAK_OR_JUMP");
        assert!(
            b6581_hit.peak_value > 0.65 && b6581_hit.peak_value < 0.75,
            "6581 0x60 -> 0x70 must measure ~0.70 oct (got {})", b6581_hit.peak_value
        );
        assert_eq!(b6581_hit.severity, Severity::Med as u8);

        // 2a. ILLEGAL_MODULATION: RingMod on V0 next to unrelated audible V2 fires with antagonist_voice=2.
        let insts_im = [
            NativeTrackerPreviewInst {
                ad: 0x08, sr: 0xF5, gate_timer: 0x02, first_wave: 0x09,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x08, sr: 0xF5, gate_timer: 0x02, first_wave: 0x09,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 3, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];
        let wt_im_l = [0x15_u8, 0xFF, 0x41, 0xFF];
        let wt_im_r = [0x00_u8, 0x00, 0x00, 0x00];
        let mut rows_im = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        rows_im[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows_im[2 * total_rows] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 2, cmd: 0, data: 0 };
        let mut attrs_im = vec![NativeTickAttribution::default(); 3 * total_rows];
        for r in 0..total_rows {
            attrs_im[r].preset_id = 1;
            attrs_im[2 * total_rows + r].preset_id = 2;
        }
        let sid_im = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_im,
                insts: &insts_im,
                wt_l: &wt_im_l,
                wt_r: &wt_im_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_im = analyze_sng_diagnostics(&sid_im, &attrs_im, total_rows);
        let im_hit = spans_im.iter().find(|s| s.factor_code == FactorCode::IllegalModulation as u16 && s.target_voice == 0)
            .expect("RingMod on V0 next to unrelated audible V2 must fire ILLEGAL_MODULATION");
        assert_eq!(im_hit.antagonist_voice, 2);
        assert_eq!(im_hit.severity, Severity::High as u8);
        assert!((im_hit.peak_value - 2.0).abs() < 1e-4);

        // 2b. Silent dedicated modulator (ad=0, sr=0) WITH attrs_im must NOT fire ILLEGAL_MODULATION (1-tick 0x19 reset -> 0x11 WT).
        let wt_sil_l = [0x15_u8, 0xFF, 0x11, 0xFF];
        let wt_sil_r = [0x00_u8, 0x00, 0x00, 0x00];
        let insts_sil = [
            insts_im[0],
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0x00, gate_timer: 0x02, first_wave: 0x19,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 3, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];
        let sid_sil = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_im,
                insts: &insts_sil,
                wt_l: &wt_sil_l,
                wt_r: &wt_sil_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_sil = analyze_sng_diagnostics(&sid_sil, &attrs_im, total_rows);
        assert!(
            !spans_sil.iter().any(|s| s.factor_code == FactorCode::IllegalModulation as u16),
            "Silent dedicated modulator (even with 1-tick 0x19 reset) must NOT fire ILLEGAL_MODULATION, got: {spans_sil:?}"
        );

        // 2c. 3-OFF muted V2 (`$D418 |= 0x80`, `$D417 & 0x04 == 0`) must NOT fire mod_neighbor_audible.
        let mut sid_3off = sid_im;
        for snap in &mut sid_3off.tick_snapshots {
            snap.chip_regs[0][23] &= !0x04;
            snap.chip_regs[0][24] |= 0x80;
        }
        let spans_3off = analyze_sng_diagnostics(&sid_3off, &attrs_im, total_rows);
        assert!(
            !spans_3off.iter().any(|s| s.factor_code == FactorCode::IllegalModulation as u16),
            "3-OFF muted V2 modulator must NOT fire ILLEGAL_MODULATION, got: {spans_3off:?}"
        );

        // 1c. FILTER_LEAK_OR_JUMP: large cutoff jump >= 2.0 oct (0x04 -> 0x14) keeps threshold == 0.35 (not mode flip!).
        let ft_big_cut_r = [0x31_u8, 0x04, 0x00, 0x31, 0x14, 0x00];
        let sid_big_cut = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_fj,
                insts: &insts_fj,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ft_l: &ft_l,
                ft_r: &ft_big_cut_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_big_cut = analyze_sng_diagnostics(&sid_big_cut, &[], total_rows);
        let bc_hit = spans_big_cut.iter().find(|s| s.factor_code == FactorCode::FilterLeakOrJump as u16)
            .expect("8580 0x04 -> 0x14 jump must fire FILTER_LEAK_OR_JUMP");
        assert!((bc_hit.threshold_value - 0.35).abs() < 1e-4, "big cutoff jump must keep threshold 0.35, got {}", bc_hit.threshold_value);
        assert!(bc_hit.peak_value >= 2.0, "8580 0x04 -> 0x14 must be >= 2.0 oct, got {}", bc_hit.peak_value);

        // 3a. HARD_CUT_RELEASE: sustained note (S=8) gated off with R=0 fires positive excess dB; R=5 does not.
        let insts_hc = [NativeTrackerPreviewInst {
            ad: 0x08, sr: 0x80, gate_timer: 0x02, first_wave: 0x09,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows_hc = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        rows_hc[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows_hc[4] = NativeTrackerPreviewRow { note: 0xBE, inst: 0, cmd: 0, data: 0 };
        let sid_hc = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_hc,
                insts: &insts_hc,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_hc = analyze_sng_diagnostics(&sid_hc, &[], total_rows);
        let hc_hit = spans_hc.iter().find(|s| s.factor_code == FactorCode::HardCutRelease as u16 && s.target_voice == 0)
            .expect("Sustained voice gated off with R=0 must fire HARD_CUT_RELEASE");
        assert!(hc_hit.peak_value > 0.0, "HARD_CUT_RELEASE must store positive excess dB, got {}", hc_hit.peak_value);
        assert_eq!(hc_hit.severity, Severity::Med as u8);
        assert_eq!(hc_hit.start_row, 4);

        let insts_ok = [NativeTrackerPreviewInst {
            ad: 0x08, sr: 0x85, gate_timer: 0x02, first_wave: 0x09,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let sid_ok = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_hc,
                insts: &insts_ok,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_ok = analyze_sng_diagnostics(&sid_ok, &[], total_rows);
        assert!(
            !spans_ok.iter().any(|s| s.factor_code == FactorCode::HardCutRelease as u16),
            "Voice released with R=5 must NOT fire HARD_CUT_RELEASE, got: {spans_ok:?}"
        );

        // 3b. Softened SR via 0x06 FX cmd on keyoff row (prev_sr=0x80 -> sr=0x85) must NOT fire HARD_CUT_RELEASE.
        let mut rows_hc_fx = rows_hc.clone();
        rows_hc_fx[4] = NativeTrackerPreviewRow { note: 0xBE, inst: 0, cmd: 0x06, data: 0x85 };
        let sid_hc_fx = capture_sng_bundle(
            &TrackerSongSlices {
                total_rows,
                row_times: &row_times,
                rows: &rows_hc_fx,
                insts: &insts_hc,
                wt_l: &wt_l,
                wt_r: &wt_r,
                ..Default::default()
            },
            &DiagCaptureConfig::default(),
        )
        .unwrap();
        let spans_hc_fx = analyze_sng_diagnostics(&sid_hc_fx, &[], total_rows);
        assert!(
            !spans_hc_fx.iter().any(|s| s.factor_code == FactorCode::HardCutRelease as u16),
            "Keyoff row with FX 0685 (R=5) must NOT fire HARD_CUT_RELEASE, got: {spans_hc_fx:?}"
        );
    }

    #[test]
    fn poisoned_vibrato_drift_click_glitch_resonance_spike_and_wav_intrusive_dominance() {
        let sr = 48_000_u32;

        // 1. VibratoDrift: 6 Hz vibrato with asymmetric upward drift (+42/-6 cents, mean > +18 cents)
        // vs clean 440 Hz sine negative control.
        let len_vib = sr as usize; // 1.0 s
        let mut drifted_vib = Vec::with_capacity(len_vib);
        let mut clean_sine = Vec::with_capacity(len_vib);
        let mut ph_d = 0.0_f64;
        let mut ph_c = 0.0_f64;
        for i in 0..len_vib {
            let t = i as f64 / sr as f64;
            let s = (std::f64::consts::TAU * 6.0 * t).sin();
            let ct = if s >= 0.0 { 48.0 * s } else { 6.0 * s }; // strongly asymmetric + shifted mean
            let f_d = 440.0 * 2.0_f64.powf(ct / 1200.0);
            ph_d += std::f64::consts::TAU * f_d / sr as f64;
            drifted_vib.push(0.4 * ph_d.sin() as f32);

            ph_c += std::f64::consts::TAU * 440.0 / sr as f64;
            clean_sine.push(0.4 * ph_c.sin() as f32);
        }
        let (_h, vib_drift_spans) = analyze_wav_diagnostics(&drifted_vib, &drifted_vib, sr);
        assert!(
            vib_drift_spans.iter().any(|s| s.factor_code == FactorCode::VibratoDrift as u16),
            "Asymmetric drifted 6 Hz vibrato must trigger VIBRATO_DRIFT, got: {vib_drift_spans:?}"
        );
        let (_h, clean_spans) = analyze_wav_diagnostics(&clean_sine, &clean_sine, sr);
        assert!(
            !clean_spans.iter().any(|s| s.factor_code == FactorCode::VibratoDrift as u16
                || s.factor_code == FactorCode::ClickGlitch as u16
                || s.factor_code == FactorCode::ResonanceSpike as u16),
            "Clean 440 Hz sine must not fire VibratoDrift/ClickGlitch/ResonanceSpike, got: {clean_spans:?}"
        );

        // 2. ClickGlitch: isolated step/impulse glitch in smooth 440 Hz sine wave.
        let mut clicked = clean_sine.clone();
        let glitch_idx = sr as usize / 2;
        clicked[glitch_idx] += 0.65;
        clicked[glitch_idx + 1] -= 0.65;
        let (_h, click_spans) = analyze_wav_diagnostics(&clicked, &clicked, sr);
        assert!(
            click_spans.iter().any(|s| s.factor_code == FactorCode::ClickGlitch as u16),
            "Isolated large discontinuity in smooth sine must trigger CLICK_GLITCH, got: {click_spans:?}"
        );

        // 3. ResonanceSpike: broadband sawtooth context + strong 1500 Hz narrowband resonant peak
        // vs plain sawtooth negative control.
        let mut saw_plain = Vec::with_capacity(len_vib);
        let mut p = 0.0_f64;
        for _ in 0..len_vib {
            p += 110.0 / sr as f64;
            p -= p.floor();
            saw_plain.push(0.20 * (2.0 * p - 1.0) as f32);
        }
        let (_h, saw_spans) = analyze_wav_diagnostics(&saw_plain, &saw_plain, sr);
        assert!(
            !saw_spans.iter().any(|s| s.factor_code == FactorCode::ResonanceSpike as u16),
            "Plain unfiltered sawtooth must NOT trigger RESONANCE_SPIKE, got: {saw_spans:?}"
        );
        let mut saw_res = saw_plain;
        for (i, s) in saw_res.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            *s += 0.35 * (std::f64::consts::TAU * 1500.0 * t).sin() as f32;
        }
        let (_h, res_spans) = analyze_wav_diagnostics(&saw_res, &saw_res, sr);
        assert!(
            res_spans.iter().any(|s| s.factor_code == FactorCode::ResonanceSpike as u16),
            "Broadband saw + +15 dB narrowband 1500 Hz resonance must trigger RESONANCE_SPIKE, got: {res_spans:?}"
        );

        // 4. IntrusiveDominance (standalone WAV path): sustained (>= 2.0s) narrowband 2156.25 Hz tone
        // where adjacent Bark bands stay quiet while tot_sone >= 0.5.
        let len_long = sr as usize * 3;
        let long_sine: Vec<f32> = (0..len_long)
            .map(|i| 0.0022 * (std::f64::consts::TAU * 2156.25 * (i as f64) / (sr as f64)).sin() as f32)
            .collect();
        let (_h, dom_spans) = analyze_wav_diagnostics(&long_sine, &long_sine, sr);
        if !dom_spans.iter().any(|s| s.factor_code == FactorCode::IntrusiveDominance as u16) {
            let g = crate::diagnostics::psycho::analyze_psycho(&long_sine, sr);
            let t = 50usize;
            let max_b = g.specific_loudness[t].iter().copied().fold(0.0_f32, f32::max);
            let sum_b = g.specific_loudness[t].iter().sum::<f32>().max(1e-6);
            panic!(
                "Sustained >=2s narrowband pure carrier must trigger WAV INTRUSIVE_DOMINANCE, got: {:?} (tot_l={}, share={}, flat={})",
                dom_spans, g.total_loudness[t], max_b / sum_b, g.spectral_flatness[t]
            );
        }
    }

    #[test]
    fn poisoned_sng_intrusive_dominance_filter_imd_and_sustain_chop() {
        use crate::diagnostics::capture::DiagTickSnapshot;
        use crate::diagnostics::lufs::SignalHygiene;

        let sr = 48_000_u32;
        let len = sr as usize * 3; // 3.0 s so IntrusiveDominance min_dur_ms (2000ms) fires easily
        let total_rows = 12usize;
        let frames_per_row = len / total_rows;

        let make_sine = |freq: f64, amp: f32| -> Vec<f32> {
            (0..len)
                .map(|i| amp * (std::f64::consts::TAU * freq * (i as f64) / (sr as f64)).sin() as f32)
                .collect()
        };

        // Voice 0 loud (0.65), Voice 1 quiet (0.045 -> still >0.25 sone so active_cnt >= 2, share > 0.58)
        // Voice 0 drops > 24 dB mid-gate at 2.4s..2.65s so [0..2.4s] remains unbroken >= 2.0s for IntrusiveDominance!
        let mut v0 = make_sine(440.0, 0.65);
        let chop_start = (sr as usize * 24) / 10;
        let chop_end = (sr as usize * 265) / 100;
        for s in &mut v0[chop_start..chop_end] {
            *s *= 0.01; // -40 dB mid-gate chop
        }
        let v1 = make_sine(660.0, 0.045);
        let v2 = vec![0.0_f32; len];

        let mut master = vec![0.0_f32; len];
        for i in 0..len {
            master[i] = v0[i] + v1[i];
        }
        // Chip IMD residual > -18 dB relative to chip_out when filt_mask has >= 2 voices active (0x03)
        let imd = make_sine(220.0, 0.25);

        let mut snaps = Vec::with_capacity(total_rows);
        for r in 0..total_rows {
            let mut regs = [[0u8; 25]; 3];
            regs[0][4] = 0x11; // V0 gate ON
            regs[0][6] = 0xF0;
            regs[0][11] = 0x11; // V1 gate ON
            regs[0][13] = 0xF0;
            regs[0][23] = 0x03; // V0+V1 filtered -> >= 2 voices in filter for IMD check
            regs[0][24] = 0x1F;
            snaps.push(DiagTickSnapshot {
                start_frame: r * frames_per_row,
                end_frame: (r + 1) * frames_per_row,
                row_idx: r,
                tick_in_row: 0,
                chip_regs: regs,
            });
        }

        let sid = DiagSidBundle {
            sample_rate: sr,
            num_sids: 1,
            total_frames: len,
            stereo_mode: 0,
            chip_is_6581: [true, false, false],
            chip_scale: 1.0,
            loop_seam_frame: None,
            loop_seam_max_step: 0.0,
            chip_pan: [(1.0, 1.0); 3],
            sid_master_l: master.clone(),
            sid_master_r: master.clone(),
            sid_master_mono: master.clone(),
            chip_out: vec![master.clone()],
            quiescent_out: vec![vec![0.0_f32; len]],
            imd_residual: vec![imd],
            sid_pre: vec![v0.clone(), v1.clone(), v2.clone()],
            sid_post_solo: vec![v0, v1, v2],
            tick_snapshots: snaps,
            raw_hygiene: SignalHygiene::default(),
            norm_gain: 1.0,
            chip_max_imd_residual: [0.25, 0.0, 0.0],
            chip_rms_imd_residual: [0.18, 0.0, 0.0],
            chip_max_quiescent_pop: [0.0; 3],
            voice_pre_rms: [0.0; 9],
            voice_post_rms: [0.0; 9],
        };

        let spans = analyze_sng_diagnostics(&sid, &[], total_rows);
        assert!(
            spans.iter().any(|s| s.factor_code == FactorCode::IntrusiveDominance as u16 && s.target_voice == 0),
            "Dominant Voice 0 (>58% loudness) must trigger SNG INTRUSIVE_DOMINANCE, got: {spans:?}"
        );
        assert!(
            spans.iter().any(|s| s.factor_code == FactorCode::Filter6581Imd as u16),
            "Large IMD residual with >=2 filtered voices must trigger FILTER_6581_IMD, got: {spans:?}"
        );
        assert!(
            spans.iter().any(|s| s.factor_code == FactorCode::SustainChop as u16 && s.target_voice == 0),
            "Sudden -40 dB mid-gate drop must trigger SUSTAIN_CHOP, got: {spans:?}"
        );

        // Negative control: balanced V0/V1 (equal amplitude), zero IMD, no sustain drop -> none of the 3 fire!
        let bal_v0 = make_sine(440.0, 0.30);
        let bal_v1 = make_sine(660.0, 0.30);
        let bal_master: Vec<f32> = bal_v0.iter().zip(bal_v1.iter()).map(|(a, b)| a + b).collect();
        let mut sid_clean = sid;
        sid_clean.sid_master_l = bal_master.clone();
        sid_clean.sid_master_r = bal_master.clone();
        sid_clean.sid_master_mono = bal_master.clone();
        sid_clean.chip_out = vec![bal_master];
        sid_clean.imd_residual = vec![vec![0.0_f32; len]];
        sid_clean.sid_pre[0] = bal_v0.clone();
        sid_clean.sid_pre[1] = bal_v1.clone();
        sid_clean.sid_post_solo[0] = bal_v0;
        sid_clean.sid_post_solo[1] = bal_v1;
        let clean_spans = analyze_sng_diagnostics(&sid_clean, &[], total_rows);
        for code in [
            FactorCode::IntrusiveDominance,
            FactorCode::Filter6581Imd,
            FactorCode::SustainChop,
        ] {
            assert!(
                !clean_spans.iter().any(|s| s.factor_code == code as u16),
                "Balanced clean SNG must not fire {code:?}, got: {clean_spans:?}"
            );
        }
    }
}
