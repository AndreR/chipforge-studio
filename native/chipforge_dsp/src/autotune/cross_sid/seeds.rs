use crate::autotune::eval::{
    make_cross_filter, maybe_inherit_primary_vibrato, render_layer_wavs_with_peak,
    strip_ringmod_sync_bits,
};
use crate::autotune::seeds::{clamp_cmd_setsr_invariant, set_wt_rows_with_loop};
use crate::autotune::variants::{harmonic_idx_to_wt_note, DiffPhase, DiffSpecCompass};
use super::*;
use super::screen::{is_low_res_or_inactive_filter, select_low_res_filter_candidate_idx};

pub(in crate::autotune) fn build_cross_sid_candidate_library(
    base_g1: &SidGenome,
    multispeed: i32,
) -> Vec<CrossSidCandGroup> {
    let ms = multispeed.max(0);
    let mut library: Vec<CrossSidCandGroup> = Vec::with_capacity(110);
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    // Role A1 — Short Transient / Hammer / Chiff Layer (S = 0 so sustain is untouched!)
    let mut role_a_filters = Vec::with_capacity(10);
    for &cut in &[0x48u8, 0x70, 0x98, 0xC0] {
        for &res in &[2u8, 6] {
            role_a_filters.push(make_cross_filter(0xA0, cut, res));
        }
    }
    for &cut in &[0x40u8, 0x78] {
        role_a_filters.push(make_cross_filter(0xC0, cut, 2));
    }

    for &(ad, sr) in &[(0x02u8, 0x02u8), (0x04, 0x04), (0x06, 0x05)] {
        for &w in &[0x81u8, 0x41, 0x21, 0x51] {
            let note_opts: &[u8] = if w == 0x81 {
                &[0x00, 0x80 | 48, 0x80 | 68]
            } else {
                &[0x00, 0x0C]
            };
            for &wt_n in note_opts {
                let mut g = SidGenome {
                    ad,
                    sr, // S == 0
                    gatetimer: base_g1.gatetimer,
                    firstwave: 0xFF,
                    role_ch: 0,
                    pt_init: base_pt,
                    ..Default::default()
                };
                set_wt_rows_with_loop(&mut g, &[(w, wt_n)], -1);
                sanitize_pulsetable(&mut g);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                strip_ringmod_sync_bits(&mut g);
                maybe_inherit_primary_vibrato(&mut g, base_g1);
                library.push(CrossSidCandGroup {
                    genome: g,
                    detune_cents: 0.0,
                    role: 0,
                    filters: role_a_filters.clone(),
                    cand_vols: &[2, 4, 7, 11, 15],
                });
            }
        }
    }

    // Role A2 — Sustained Low-Volume Breath / Air Noise (0x81 with BP/HP, vol = 2..5..15)
    let mut role_a_breath_filters = Vec::with_capacity(8);
    for &cut in &[0x50u8, 0x78, 0xA8] {
        for &res in &[2u8, 5] {
            role_a_breath_filters.push(make_cross_filter(0xA0, cut, res));
        }
    }
    for &cut in &[0x58u8, 0x88] {
        role_a_breath_filters.push(make_cross_filter(0xC0, cut, 2));
    }
    for &(ad, sr) in &[(0x29u8, 0xC8u8), (0x08, 0xA8)] {
        for &wt_n in &[0x00u8, 0x80 | 48, 0x80 | 68] {
            let mut g = SidGenome {
                ad,
                sr,
                gatetimer: base_g1.gatetimer,
                firstwave: 0xFF,
                role_ch: 0,
                pt_init: base_pt,
                ..Default::default()
            };
            set_wt_rows_with_loop(&mut g, &[(0x81, wt_n)], -1);
            sanitize_pulsetable(&mut g);
            enforce_nohr_noise_invariant(&mut g, ms);
            clamp_cmd_setsr_invariant(&mut g);
            strip_ringmod_sync_bits(&mut g);
            library.push(CrossSidCandGroup {
                genome: g,
                detune_cents: 0.0,
                role: 3,
                filters: role_a_breath_filters.clone(),
                cand_vols: &[2, 3, 5, 8, 15],
            });
        }
    }

    // Role B — Upper Harmonic Overtones & Formant Layer (+12, +19, +24 semitones; BP 0xA0 & LP 0x90)
    let mut role_b_filters = Vec::with_capacity(11);
    for &cut in &[0x38u8, 0x58, 0x78, 0xA0] {
        for &res in &[3u8, 6] {
            role_b_filters.push(make_cross_filter(0xA0, cut, res));
        }
    }
    for &cut in &[0x28u8, 0x50, 0x80] {
        role_b_filters.push(make_cross_filter(0x90, cut, 2));
    }
    let mut role_b_adsrs: Vec<(u8, u8)> = vec![(base_g1.ad, base_g1.sr)];
    if !role_b_adsrs.contains(&(0x39u8, 0xA8u8)) {
        role_b_adsrs.push((0x39u8, 0xA8u8));
    }
    for &w in &[0x11u8, 0x21, 0x41, 0x61] {
        for &wt_n in &[0x00u8, 0x0C, 0x13, 0x18] {
            let det_opts: &[f32] = if wt_n <= 0x0C { &[0.0f32, 6.0] } else { &[0.0f32] };
            for &(ad, sr) in &role_b_adsrs {
                for &det in det_opts {
                    let mut g = SidGenome {
                        ad,
                        sr,
                        gatetimer: base_g1.gatetimer,
                        firstwave: 0xFF,
                        role_ch: 0,
                        pt_init: base_pt,
                        ..Default::default()
                    };
                    set_wt_rows_with_loop(&mut g, &[(w, wt_n)], -1);
                    sanitize_pulsetable(&mut g);
                    enforce_nohr_noise_invariant(&mut g, ms);
                    clamp_cmd_setsr_invariant(&mut g);
                    strip_ringmod_sync_bits(&mut g);
                    maybe_inherit_primary_vibrato(&mut g, base_g1);
                    library.push(CrossSidCandGroup {
                        genome: g,
                        detune_cents: det,
                        role: 1,
                        filters: role_b_filters.clone(),
                        cand_vols: &[2, 4, 7, 11, 15],
                    });
                }
            }
        }
    }

    // Role C — Detuned Unison / Ensemble Layer (±6..±10 cents)
    let mut role_c_filters = Vec::with_capacity(7);
    for &cut in &[0x30u8, 0x58, 0x88, 0xB8] {
        role_c_filters.push(make_cross_filter(0x90, cut, 2));
    }
    for &cut in &[0x48u8, 0x78] {
        role_c_filters.push(make_cross_filter(0xB0, cut, 3));
    }
    role_c_filters.push(FilterSpec {
        filt_enabled: 1,
        filt_mode: 0x90,
        filt_cutoff: 0x28,
        filt_res: 3,
        filt_voice_mask: 0x07,
        filt_env_start: 0xB0,
        filt_env_ticks: 18,
        filt_env_step: -6,
        ..FilterSpec::default()
    });

    let mut role_c_base_genomes: Vec<SidGenome> = Vec::with_capacity(5);
    for &pw in &[0x0320u16, 0x0680] {
        let mut g = *base_g1;
        g.role_ch = 0;
        g.pt_init = pw;
        g.pt_lfo_speed = 4;
        g.pt_lfo_ticks = 28;
        strip_ringmod_sync_bits(&mut g);
        sanitize_pulsetable(&mut g);
        enforce_nohr_noise_invariant(&mut g, ms);
        clamp_cmd_setsr_invariant(&mut g);
        role_c_base_genomes.push(g);
    }
    for &(w, pw) in &[(0x41u8, 0x0320u16), (0x41, 0x0680), (0x21, base_pt), (0x11, base_pt)] {
        let mut g = SidGenome {
            ad: base_g1.ad,
            sr: base_g1.sr,
            gatetimer: base_g1.gatetimer,
            firstwave: 0xFF,
            role_ch: 0,
            pt_init: pw,
            pt_lfo_speed: if w == 0x41 { 4 } else { 0 },
            pt_lfo_ticks: if w == 0x41 { 28 } else { 0 },
            ..Default::default()
        };
        set_wt_rows_with_loop(&mut g, &[(w, 0x00)], -1);
        sanitize_pulsetable(&mut g);
        enforce_nohr_noise_invariant(&mut g, ms);
        clamp_cmd_setsr_invariant(&mut g);
        strip_ringmod_sync_bits(&mut g);
        maybe_inherit_primary_vibrato(&mut g, base_g1);
        role_c_base_genomes.push(g);
    }
    for g in role_c_base_genomes {
        for &det in &[6.0f32, -6.0, 10.0, -10.0] {
            library.push(CrossSidCandGroup {
                genome: g,
                detune_cents: det,
                role: 2,
                filters: role_c_filters.clone(),
                cand_vols: &[4, 8, 12, 15],
            });
        }
    }

    // Role D — Inharmonic / Metallic / Bell / Wood Partial Stacks (non-octave intervals & resonant BP/HP)
    let mut role_d_filters = Vec::with_capacity(8);
    for &cut in &[0x38u8, 0x60, 0x88, 0xB8] {
        role_d_filters.push(make_cross_filter(0xA0, cut, 9));
        role_d_filters.push(make_cross_filter(0xA0, cut, 13));
    }
    for &cut in &[0x50u8, 0x90] {
        role_d_filters.push(make_cross_filter(0xC0, cut, 8));
    }
    let role_d_adsrs: [(u8, u8); 3] = [(0x03u8, 0x05u8), (0x06, 0x09), (0x08, 0x48)];
    for &(ad, sr) in &role_d_adsrs {
        for &w in &[0x11u8, 0x41, 0x51] {
            // Generic non-octave / inharmonic relative semitone offsets (`wt_note` in GT2, not MIDI program numbers)
            for &wt_n in &[7u8, 10, 14, 17, 22, 27] {
                let mut g = SidGenome {
                    ad,
                    sr,
                    gatetimer: base_g1.gatetimer,
                    firstwave: 0xFF,
                    role_ch: 0,
                    pt_init: 0x0400,
                    ..Default::default()
                };
                set_wt_rows_with_loop(&mut g, &[(w, wt_n)], -1);
                sanitize_pulsetable(&mut g);
                enforce_nohr_noise_invariant(&mut g, ms);
                clamp_cmd_setsr_invariant(&mut g);
                strip_ringmod_sync_bits(&mut g);
                library.push(CrossSidCandGroup {
                    genome: g,
                    detune_cents: 10.0,
                    role: 4,
                    filters: role_d_filters.clone(),
                    cand_vols: &[3, 6, 10, 15],
                });
            }
        }
    }

    // Role E — Resonant Formant & Rapid Pitch-Sweep SFX Stacks (Bird/Rotor/Wood/Organ)
    let mut role_e_filters = Vec::with_capacity(6);
    for &cut in &[0x48u8, 0x78, 0xB0] {
        role_e_filters.push(make_cross_filter(0xA0, cut, 14));
        role_e_filters.push(make_cross_filter(0xB0, cut, 8));
    }
    let mut g_sweep_up = SidGenome {
        ad: 0x04,
        sr: 0x86,
        gatetimer: base_g1.gatetimer,
        firstwave: 0xFF,
        pt_init: base_pt,
        ..Default::default()
    };
    set_wt_rows_with_loop(&mut g_sweep_up, &[(0x11, 0x00), (0xF1, 0x0A), (0x00, 0x80)], 2);
    sanitize_pulsetable(&mut g_sweep_up);
    enforce_nohr_noise_invariant(&mut g_sweep_up, ms);
    clamp_cmd_setsr_invariant(&mut g_sweep_up);
    strip_ringmod_sync_bits(&mut g_sweep_up);

    let mut g_sweep_dn = g_sweep_up;
    set_wt_rows_with_loop(&mut g_sweep_dn, &[(0x41, 0x0C), (0xF2, 0x0C), (0x00, 0x80)], 2);
    sanitize_pulsetable(&mut g_sweep_dn);
    enforce_nohr_noise_invariant(&mut g_sweep_dn, ms);
    clamp_cmd_setsr_invariant(&mut g_sweep_dn);
    strip_ringmod_sync_bits(&mut g_sweep_dn);

    for g in [g_sweep_up, g_sweep_dn] {
        library.push(CrossSidCandGroup {
            genome: g,
            detune_cents: 0.0,
            role: 5,
            filters: role_e_filters.clone(),
            cand_vols: &[4, 8, 12, 15],
        });
    }

    library
}

/// Detects genuine secondary re-attack / delayed swell onset delays in frames (`1..=49`)
/// directly from `ref_feats` (`rms`, `gate_frames`) scaled by `multispeed`, always keeping
/// fine `1..=3` flam delays plus any signal-driven secondary attack offset (`50..=240 ms`).
pub(super) fn detect_signal_delay_frames_from_features(ref_feats: &[AudioFeatures], multispeed: i32) -> Vec<u8> {
    let mut delays: Vec<u8> = vec![1, 2, 3];
    // Multispeed 0 encodes 0.5x (25 Hz) in FastGt2SidRenderer.
    let ms = if multispeed <= 0 { 0.5f32 } else { multispeed as f32 };
    for rf in ref_feats {
        if rf.rms.len() < 6 {
            continue;
        }
        // Frame rate in `AudioFeatures` is 50 Hz (20 ms hop).
        let early_end = rf.rms.len().min(4);
        let mut peak_idx = 0usize;
        let mut early_peak = 0.0f32;
        for (f, &rms_val) in rf.rms.iter().enumerate().take(early_end) {
            if rms_val > early_peak {
                early_peak = rms_val;
                peak_idx = f;
            }
        }
        if early_peak <= 1e-4 {
            continue;
        }
        let search_start = (peak_idx + 2).max(3);
        let search_end = rf.rms.len().saturating_sub(1).min(13); // up to ~260 ms
        if search_start >= search_end {
            continue;
        }
        let mut pre_dip = rf.rms[peak_idx];
        for &rms_val in &rf.rms[(peak_idx + 1)..search_start] {
            pre_dip = pre_dip.min(rms_val);
        }
        for f in search_start..search_end {
            pre_dip = pre_dip.min(rf.rms[f - 1]);
            let cur = rf.rms[f];
            if cur >= rf.rms[f - 1]
                && cur >= rf.rms[f + 1]
                && cur >= 0.25 * early_peak
                && cur >= 1.30 * pre_dip.max(1e-5)
            {
                let d_frames = ((f as f32) * ms).round().clamp(1.0, 49.0) as u8;
                if !delays.contains(&d_frames) {
                    delays.push(d_frames);
                }
            }
        }
    }
    delays
}

pub(super) type ScoredSeedEntry = (f32, usize, FilterSpec, u8, usize);
pub(super) type SelectedSeedTuple = (f32, SidGenome, FilterSpec, f32, u8);

pub(super) fn select_diverse_cross_sid_seeds(
    library: &[CrossSidCandGroup],
    primary: &[ScoredSeedEntry],
    secondary: &[ScoredSeedEntry],
    limit: usize,
) -> (Vec<SelectedSeedTuple>, Option<usize>) {
    let mut top_seeds: Vec<(f32, SidGenome, FilterSpec, f32, u8)> = Vec::with_capacity(limit);
    let Some(&(l0, gi0, f0, v0, _)) = primary.first() else {
        return (top_seeds, None);
    };
    if limit == 0 {
        return (top_seeds, None);
    }

    let grp0 = &library[gi0];
    top_seeds.push((l0, grp0.genome, f0, grp0.detune_cents, v0));
    if limit == 1 {
        return (top_seeds, None);
    }

    let mut seen_roles = [false; 5];
    seen_roles[(grp0.role as usize).min(4)] = true;
    for &(l, gi, f, v, _) in primary.iter().skip(1) {
        if top_seeds.len() >= limit {
            break;
        }
        let grp = &library[gi];
        let r_idx = (grp.role as usize).min(4);
        if !seen_roles[r_idx] {
            seen_roles[r_idx] = true;
            top_seeds.push((l, grp.genome, f, grp.detune_cents, v));
        }
    }

    // Ensure at least one detuned candidate is included within `limit` if available in `primary`.
    if !top_seeds.iter().any(|s| s.3.abs() > 0.5) {
        if let Some(&(l, gi, f, v, _)) = primary
            .iter()
            .find(|&&(_, gi, _, _, _)| library[gi].detune_cents.abs() > 0.5)
        {
            let grp = &library[gi];
            let det_seed = (l, grp.genome, f, grp.detune_cents, v);
            if top_seeds.len() < limit {
                top_seeds.push(det_seed);
            } else {
                top_seeds[limit - 1] = det_seed;
            }
        }
    }

    let mut used_secondary_idx: Option<usize> = None;
    if limit >= 3 && !top_seeds.iter().any(|s| is_low_res_or_inactive_filter(&s.2)) {
        let pick_lr = |slice: &[(f32, usize, FilterSpec, u8, usize)]| -> Option<usize> {
            // Prefer a detuned low-res candidate so replacing a slot can never drop detune coverage.
            let det_lr: Vec<(f32, FilterSpec)> = slice
                .iter()
                .map(|r| {
                    if library[r.1].detune_cents.abs() > 0.5 {
                        (r.0, r.2)
                    } else {
                        (f32::INFINITY, r.2)
                    }
                })
                .collect();
            if let Some(di) = select_low_res_filter_candidate_idx(&det_lr) {
                return Some(di);
            }
            let all_lr: Vec<(f32, FilterSpec)> = slice.iter().map(|r| (r.0, r.2)).collect();
            select_low_res_filter_candidate_idx(&all_lr)
        };

        let chosen = if let Some(pi) = pick_lr(primary) {
            Some((primary[pi], None))
        } else { pick_lr(secondary).map(|si| (secondary[si], Some(si))) };

        if let Some(((l, gi, f, v, _), sec_idx)) = chosen {
            let grp = &library[gi];
            let lr_seed = (l, grp.genome, f, grp.detune_cents, v);
            if top_seeds.len() < limit {
                top_seeds.push(lr_seed);
            } else {
                let detune_count = top_seeds.iter().filter(|s| s.3.abs() > 0.5).count();
                let replace_idx = (1..top_seeds.len())
                    .rev()
                    .find(|&idx| {
                        detune_count != 1
                            || top_seeds[idx].3.abs() <= 0.5
                            || lr_seed.3.abs() > 0.5
                    })
                    .unwrap_or(top_seeds.len() - 1);
                top_seeds[replace_idx] = lr_seed;
            }
            used_secondary_idx = sec_idx;
        }
    }

    (top_seeds, used_secondary_idx)
}

pub(super) fn analyze_ref_erb_band_cutoffs(ref_feats: &[AudioFeatures], is_6581: bool) -> (u8, u8, u8) {
    if ref_feats.is_empty() {
        return (0x1C, 0x48, 0x88);
    }
    let inv_n = 1.0f32 / (ref_feats.len() as f32);
    let mut mean_sust = [0.0f32; 24];
    let mut mean_att = [0.0f32; 24];
    for rf in ref_feats {
        for b in 0..24 {
            mean_sust[b] += rf.sust_erb[b] * inv_n;
            mean_att[b] += rf.att_erb[b] * inv_n;
        }
    }
    let erb_center = |b: usize| -> f64 {
        0.5 * (crate::sid_model::ERB_BAND_EDGES[b] + crate::sid_model::ERB_BAND_EDGES[b + 1])
    };

    // Low-body rolloff (0x14..0x28): weighted centroid of low/mid ERB bands 0..10
    let mut low_w_sum = 0.0f64;
    let mut low_hz_sum = 0.0f64;
    for (b, &sust_v) in mean_sust.iter().enumerate().take(10) {
        let w = (sust_v.max(0.0) as f64).powi(2);
        low_w_sum += w;
        low_hz_sum += w * erb_center(b);
    }
    let low_hz = if low_w_sum > 1e-6 {
        (low_hz_sum / low_w_sum).clamp(180.0, 950.0)
    } else {
        420.0
    };
    let lp_cut = hz_to_gt2_cutoff_byte(low_hz as f32, is_6581).clamp(0x14, 0x28);

    // Mid formant peak (500..2200 Hz)
    let mut mid_best_hz = 1050.0f64;
    let mut mid_best_val = -1.0f32;
    for (b, &sust_v) in mean_sust.iter().enumerate() {
        let c = erb_center(b);
        if (500.0..=2200.0).contains(&c) && sust_v > mid_best_val {
            mid_best_val = sust_v;
            mid_best_hz = c;
        }
    }
    let mid_cut = hz_to_gt2_cutoff_byte(mid_best_hz as f32, is_6581).clamp(0x20, 0x88);

    // Upper brilliance / breath band peak (2200..6500 Hz)
    let mut hi_best_hz = 3600.0f64;
    let mut hi_best_val = -1.0f32;
    for b in 0..24 {
        let c = erb_center(b);
        if (2200.0..=6500.0).contains(&c) {
            let v = 0.6 * mean_sust[b] + 0.4 * mean_att[b];
            if v > hi_best_val {
                hi_best_val = v;
                hi_best_hz = c;
            }
        }
    }
    let hi_cut = hz_to_gt2_cutoff_byte(hi_best_hz as f32, is_6581).clamp(0x48, 0xC8);

    (lp_cut, mid_cut, hi_cut)
}

#[inline]
pub(super) fn make_clean_cross_genome(
    ad: u8,
    sr: u8,
    gatetimer: u8,
    pt_init: u16,
    wave: u8,
    wt_note: u8,
    multispeed: i32,
) -> SidGenome {
    let mut g = SidGenome {
        ad,
        sr,
        gatetimer,
        firstwave: 0xFF,
        role_ch: 0,
        pt_init: if pt_init != 0 { pt_init } else { 0x0580 },
        ..Default::default()
    };
    set_wt_rows_with_loop(&mut g, &[(wave, wt_note)], -1);
    sanitize_pulsetable(&mut g);
    enforce_nohr_noise_invariant(&mut g, multispeed.max(0));
    clamp_cmd_setsr_invariant(&mut g);
    strip_ringmod_sync_bits(&mut g);
    g
}

#[inline]
#[allow(clippy::too_many_arguments)]
pub(super) fn make_clean_cross_genome_synced(
    ad: u8,
    sr: u8,
    gatetimer: u8,
    pt_init: u16,
    wave: u8,
    wt_note: u8,
    multispeed: i32,
    primary: &SidGenome,
) -> SidGenome {
    let mut g = make_clean_cross_genome(ad, sr, gatetimer, pt_init, wave, wt_note, multispeed);
    maybe_inherit_primary_vibrato(&mut g, primary);
    g
}

#[allow(clippy::too_many_arguments)]
pub(super) fn build_analytical_2band_seed(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> (f32, [CrossSidLayerSpec; 2]) {
    let (lp_cut, mid_cut, hi_cut) = analyze_ref_erb_band_cutoffs(ref_feats, renderer.is_6581);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    let mut chip0_cands = Vec::with_capacity(3);
    chip0_cands.push(CrossSidLayerSpec {
        genome: *base_g1,
        filter: make_cross_filter(0x90, lp_cut, 3),
        detune_cents: 0.0,
        vol: 15,
    });
    if base_f1.filt_enabled != 0 {
        chip0_cands.push(CrossSidLayerSpec {
            genome: *base_g1,
            filter: *base_f1,
            detune_cents: 0.0,
            vol: 15,
        });
    }
    chip0_cands.push(CrossSidLayerSpec {
        genome: make_clean_cross_genome_synced(
            base_g1.ad,
            base_g1.sr,
            base_g1.gatetimer,
            base_pt,
            0x41,
            0x00,
            multispeed,
            base_g1,
        ),
        filter: make_cross_filter(0x90, lp_cut, 2),
        detune_cents: 0.0,
        vol: 15,
    });

    let mut chip1_cands = Vec::with_capacity(6);
    // Mid/High BP Formants
    for &(w, n_off, cut, vol) in &[
        (0x21u8, 0x00u8, mid_cut, 10u8),
        (0x41, 0x0C, mid_cut, 10),
        (0x11, 0x0C, hi_cut.min(0x78), 11),
    ] {
        chip1_cands.push(CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                base_g1.ad,
                base_g1.sr,
                base_g1.gatetimer,
                base_pt,
                w,
                n_off,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, cut, 5),
            detune_cents: 5.0,
            vol,
        });
    }
    // Filter-Envelope Attack/Brilliance Sweep
    let att_a = ((base_g1.ad >> 4) & 0x0F).min(2);
    let rel_r = (base_g1.sr & 0x0F).max(4);
    let sweep_ad = (att_a << 4) | 5;
    let sweep_sr = (2 << 4) | rel_r;
    for &(w, n_off, vol) in &[(0x21u8, 0x00u8, 9u8), (0x61, 0x00, 8), (0x41, 0x0C, 8)] {
        let mut f_sw = make_cross_filter(0x90, 0x2C, 4);
        f_sw.filt_env_start = 0xD8;
        f_sw.filt_env_ticks = 14;
        f_sw.filt_env_step = -8;
        chip1_cands.push(CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                w,
                n_off,
                multispeed,
                base_g1,
            ),
            filter: f_sw,
            detune_cents: 5.0,
            vol,
        });
    }

    // Dynamic signal-driven filter-envelope / ft_len sweep candidates from spectral centroid slope
    let dyn_sweeps_2b = build_signal_filter_sweep_specs(ref_feats, samples, multispeed, renderer.is_6581, 0x90, 4);
    for f_dyn in dyn_sweeps_2b {
        chip1_cands.push(CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                0x21,
                0x00,
                multispeed,
                base_g1,
            ),
            filter: f_dyn,
            detune_cents: 5.0,
            vol: 9,
        });
    }

    let mut pairs = Vec::with_capacity(chip0_cands.len() * chip1_cands.len());
    for i0 in 0..chip0_cands.len() {
        for i1 in 0..chip1_cands.len() {
            pairs.push((i0, i1));
        }
    }
    if crate::cuda_backend::global_cuda_engine()
        .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
    {
        let tier_specs: Vec<(Vec<CrossSidLayerTuple<'_>>, i32)> = pairs
            .iter()
            .map(|&(i0, i1)| {
                let c0 = &chip0_cands[i0];
                let c1 = &chip1_cands[i1];
                (
                    vec![
                        (&c0.genome, active_filter_opt(&c0.filter), c0.detune_cents, c0.vol),
                        (&c1.genome, active_filter_opt(&c1.filter), c1.detune_cents, c1.vol),
                    ],
                    1,
                )
            })
            .collect();
        let losses = eval_cross_sid_tiers_batch_ms_ex(
            &tier_specs,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        let mut best_loss = f32::INFINITY;
        let mut best_pair = [chip0_cands[0], chip1_cands[0]];
        for (&(i0, i1), l) in pairs.iter().zip(losses) {
            if l < best_loss {
                best_loss = l;
                best_pair = [chip0_cands[i0], chip1_cands[i1]];
            }
        }
        return (best_loss, best_pair);
    }

    let render_c = |c: &CrossSidLayerSpec| {
        render_layer_wavs_with_peak(
            &c.genome,
            &c.filter,
            c.detune_cents,
            samples,
            ref_feats,
            renderer,
            aa_decim,
        )
    };
    let (c0_wavs, c1_wavs): (Vec<_>, Vec<_>) = if use_par {
        rayon::join(
            || chip0_cands.par_iter().map(render_c).collect(),
            || chip1_cands.par_iter().map(render_c).collect(),
        )
    } else {
        (
            chip0_cands.iter().map(render_c).collect(),
            chip1_cands.iter().map(render_c).collect(),
        )
    };
    let eval_pair = |&(i0, i1): &(usize, usize)| -> (f32, [CrossSidLayerSpec; 2]) {
        let layers = [chip0_cands[i0], chip1_cands[i1]];
        let wavs = [c0_wavs[i0].0.clone(), c1_wavs[i1].0.clone()];
        let peaks = [c0_wavs[i0].1.clone(), c1_wavs[i1].1.clone()];
        let raw_peaks = [c0_wavs[i0].2.clone(), c1_wavs[i1].2.clone()];
        let l = eval_joint_layers_with_cache(
            &wavs,
            &peaks,
            &raw_peaks,
            &layers,
            None,
            samples,
            ref_feats,
            &dyns,
            renderer.sr,
            multispeed,
            brightness,
        );
        (l, layers)
    };
    let pair_results: Vec<(f32, [CrossSidLayerSpec; 2])> = if use_par {
        pairs.par_iter().map(eval_pair).collect()
    } else {
        pairs.iter().map(eval_pair).collect()
    };
    let mut best_loss = f32::INFINITY;
    let mut best_pair = [chip0_cands[0], chip1_cands[0]];
    for (l, layers) in pair_results {
        if l < best_loss {
            best_loss = l;
            best_pair = layers;
        }
    }
    (best_loss, best_pair)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn build_analytical_3band_seed(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> (f32, [CrossSidLayerSpec; 3]) {
    let (lp_cut, mid_cut, hi_cut) = analyze_ref_erb_band_cutoffs(ref_feats, renderer.is_6581);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    // Chip 0: Low Body / Fundamental (LP 0x90, 0x14..0x28, vol=15, det=0)
    let mut chip0_cands = Vec::with_capacity(3);
    chip0_cands.push(CrossSidLayerSpec {
        genome: *base_g1,
        filter: make_cross_filter(0x90, lp_cut, 3),
        detune_cents: 0.0,
        vol: 15,
    });
    if base_f1.filt_enabled != 0 {
        chip0_cands.push(CrossSidLayerSpec {
            genome: *base_g1,
            filter: *base_f1,
            detune_cents: 0.0,
            vol: 15,
        });
    }
    chip0_cands.push(CrossSidLayerSpec {
        genome: make_clean_cross_genome_synced(
            base_g1.ad,
            base_g1.sr,
            base_g1.gatetimer,
            base_pt,
            0x41,
            0x00,
            multispeed,
            base_g1,
        ),
        filter: make_cross_filter(0x90, lp_cut, 2),
        detune_cents: 0.0,
        vol: 15,
    });

    // Chip 1: Mid Formant / Harmonic Core (BP 0xA0 / LP+BP 0xB0 mapped from mid-band ERB peak)
    let chip1_cands = [
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                base_g1.ad,
                base_g1.sr,
                base_g1.gatetimer,
                base_pt,
                0x21,
                0x00,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, mid_cut, 5),
            detune_cents: 5.0,
            vol: 10,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x39,
                0xA8,
                base_g1.gatetimer,
                base_pt,
                0x41,
                0x0C,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xB0, mid_cut, 4),
            detune_cents: 5.0,
            vol: 10,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                base_g1.ad,
                base_g1.sr,
                base_g1.gatetimer,
                base_pt,
                0x11,
                0x0C,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xB0, mid_cut, 4),
            detune_cents: 6.0,
            vol: 11,
        },
    ];

    // Chip 2: Variant A (Filter-Env Attack/Brilliance Sweep) + Variant B (Upper Formant / Breath Air)
    let att_a = ((base_g1.ad >> 4) & 0x0F).min(2);
    let rel_r = (base_g1.sr & 0x0F).max(4);
    let sweep_ad = (att_a << 4) | 5;
    let sweep_sr = (2 << 4) | rel_r;
    let mut f_sweep_lp = make_cross_filter(0x90, 0x30, 4);
    f_sweep_lp.filt_env_start = 0xD8;
    f_sweep_lp.filt_env_ticks = 14;
    f_sweep_lp.filt_env_step = -8;
    let mut f_sweep_bp = make_cross_filter(0xB0, 0x38, 4);
    f_sweep_bp.filt_env_start = 0xE0;
    f_sweep_bp.filt_env_ticks = 12;
    f_sweep_bp.filt_env_step = -9;

    let (min_seed_p, max_seed_p) = sample_pitch_bounds(samples);
    let mut chip2_cands = vec![
        // Variant A1: Saw/Pulse attack filter sweep
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                0x21,
                0x00,
                multispeed,
                base_g1,
            ),
            filter: f_sweep_lp,
            detune_cents: -5.0,
            vol: 8,
        },
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                0x41,
                0x0C,
                multispeed,
                base_g1,
            ),
            filter: f_sweep_bp,
            detune_cents: -5.0,
            vol: 8,
        },
        // Variant B1: Upper +12/+19 BP formant
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x39,
                0xA8,
                base_g1.gatetimer,
                base_pt,
                0x41,
                0x13,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, hi_cut.min(0x88), 4),
            detune_cents: -6.0,
            vol: 6,
        },
        // Variant B2: Sustained low-volume breath noise
        CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                0x18,
                0xB8,
                base_g1.gatetimer,
                base_pt,
                0x81,
                0x80 | 58,
                multispeed,
                base_g1,
            ),
            filter: make_cross_filter(0xA0, hi_cut.clamp(0x50, 0xA8), 4),
            detune_cents: 0.0,
            vol: 4,
        },
    ];
    // Variant B2b: Sub-Octave (-12 semitones) & Tierce (+28 semitones) for Organ/Bass/Piano sub-resonance
    let b2b_sub = CrossSidLayerSpec {
        genome: make_clean_cross_genome_synced(
            0x19, 0xB8, base_g1.gatetimer, base_pt, 0x41, 0x00, multispeed, base_g1,
        ),
        filter: make_cross_filter(0x90, 0x38, 2),
        detune_cents: -1200.0,
        vol: 7,
    };
    if layer_pitch_in_gt2_range(min_seed_p, max_seed_p, b2b_sub.detune_cents, &b2b_sub.genome) {
        chip2_cands.push(b2b_sub);
    }
    let b2b_tierce = CrossSidLayerSpec {
        genome: make_clean_cross_genome_synced(
            0x19, 0xA8, base_g1.gatetimer, base_pt, 0x11, 0x00, multispeed, base_g1,
        ),
        filter: make_cross_filter(0xA0, 0x70, 3),
        detune_cents: 2800.0,
        vol: 4,
    };
    if layer_pitch_in_gt2_range(min_seed_p, max_seed_p, b2b_tierce.detune_cents, &b2b_tierce.genome) {
        chip2_cands.push(b2b_tierce);
    }

    // Dynamic signal-driven filter-envelope / ft_len sweep candidates from spectral centroid slope
    let dyn_sweeps_3b = build_signal_filter_sweep_specs(ref_feats, samples, multispeed, renderer.is_6581, 0x90, 4);
    for f_dyn in dyn_sweeps_3b {
        chip2_cands.push(CrossSidLayerSpec {
            genome: make_clean_cross_genome_synced(
                sweep_ad,
                sweep_sr,
                base_g1.gatetimer,
                base_pt,
                0x21,
                0x00,
                multispeed,
                base_g1,
            ),
            filter: f_dyn,
            detune_cents: -5.0,
            vol: 8,
        });
    }

    let mut triplets = Vec::with_capacity(chip0_cands.len() * chip1_cands.len() * chip2_cands.len());
    for i0 in 0..chip0_cands.len() {
        for i1 in 0..chip1_cands.len() {
            for i2 in 0..chip2_cands.len() {
                triplets.push((i0, i1, i2));
            }
        }
    }
    if crate::cuda_backend::global_cuda_engine()
        .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
    {
        let tier_specs: Vec<(Vec<CrossSidLayerTuple<'_>>, i32)> = triplets
            .iter()
            .map(|&(i0, i1, i2)| {
                let c0 = &chip0_cands[i0];
                let c1 = &chip1_cands[i1];
                let c2 = &chip2_cands[i2];
                (
                    vec![
                        (&c0.genome, active_filter_opt(&c0.filter), c0.detune_cents, c0.vol),
                        (&c1.genome, active_filter_opt(&c1.filter), c1.detune_cents, c1.vol),
                        (&c2.genome, active_filter_opt(&c2.filter), c2.detune_cents, c2.vol),
                    ],
                    1,
                )
            })
            .collect();
        let losses = eval_cross_sid_tiers_batch_ms_ex(
            &tier_specs,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        let mut best_loss = f32::INFINITY;
        let mut best_triplet = [chip0_cands[0], chip1_cands[0], chip2_cands[0]];
        for (&(i0, i1, i2), l) in triplets.iter().zip(losses) {
            if l < best_loss {
                best_loss = l;
                best_triplet = [chip0_cands[i0], chip1_cands[i1], chip2_cands[i2]];
            }
        }
        return (best_loss, best_triplet);
    }

    let render_c = |c: &CrossSidLayerSpec| {
        render_layer_wavs_with_peak(
            &c.genome,
            &c.filter,
            c.detune_cents,
            samples,
            ref_feats,
            renderer,
            aa_decim,
        )
    };
    let (c0_wavs, (c1_wavs, c2_wavs)): (Vec<_>, (Vec<_>, Vec<_>)) = if use_par {
        rayon::join(
            || chip0_cands.par_iter().map(render_c).collect(),
            || {
                rayon::join(
                    || chip1_cands.par_iter().map(render_c).collect(),
                    || chip2_cands.par_iter().map(render_c).collect(),
                )
            },
        )
    } else {
        (
            chip0_cands.iter().map(render_c).collect(),
            (
                chip1_cands.iter().map(render_c).collect(),
                chip2_cands.iter().map(render_c).collect(),
            ),
        )
    };
    let eval_triplet = |&(i0, i1, i2): &(usize, usize, usize)| -> (f32, [CrossSidLayerSpec; 3]) {
        let layers = [chip0_cands[i0], chip1_cands[i1], chip2_cands[i2]];
        let wavs = [
            c0_wavs[i0].0.clone(),
            c1_wavs[i1].0.clone(),
            c2_wavs[i2].0.clone(),
        ];
        let peaks = [
            c0_wavs[i0].1.clone(),
            c1_wavs[i1].1.clone(),
            c2_wavs[i2].1.clone(),
        ];
        let raw_peaks = [
            c0_wavs[i0].2.clone(),
            c1_wavs[i1].2.clone(),
            c2_wavs[i2].2.clone(),
        ];
        let l = eval_joint_layers_with_cache(
            &wavs,
            &peaks,
            &raw_peaks,
            &layers,
            None,
            samples,
            ref_feats,
            &dyns,
            renderer.sr,
            multispeed,
            brightness,
        );
        (l, layers)
    };
    let triplet_results: Vec<(f32, [CrossSidLayerSpec; 3])> = if use_par {
        triplets.par_iter().map(eval_triplet).collect()
    } else {
        triplets.iter().map(eval_triplet).collect()
    };
    let mut best_loss = f32::INFINITY;
    let mut best_triplet = [chip0_cands[0], chip1_cands[0], chip2_cands[0]];
    for (l, layers) in triplet_results {
        if l < best_loss {
            best_loss = l;
            best_triplet = layers;
        }
    }
    (best_loss, best_triplet)
}

pub(in crate::autotune) fn build_blue_island_layer_seeds(
    compass: &DiffSpecCompass,
    base_g1: &SidGenome,
    multispeed: i32,
) -> Vec<CrossSidCandGroup> {
    let ms = multispeed.max(0);
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };
    let target_cut = compass.blue_island_cutoff.clamp(0x14, 0xE8);
    let harm_note = harmonic_idx_to_wt_note(compass.missing_harmonic_idx);

    let mut blue_filters = Vec::with_capacity(18);
    for &dc in &[-10i32, 0, 10] {
        let c = ((target_cut as i32) + dc).clamp(0x14, 0xE8) as u8;
        for &res in &[4u8, 8, 12] {
            blue_filters.push(make_cross_filter(0xA0, c, res));
            blue_filters.push(make_cross_filter(0xB0, c, res));
        }
    }

    let adsrs: Vec<(u8, u8)> = match compass.blue_island_phase {
        DiffPhase::Attack => vec![(0x02, 0x02), (0x04, 0x05)],
        DiffPhase::Release => {
            let r_long = (base_g1.sr & 0x0F).max(8);
            vec![(base_g1.ad, (base_g1.sr & 0xF0) | r_long), (0x39, 0xA9)]
        }
        DiffPhase::Sustain => {
            if (base_g1.ad, base_g1.sr) == (0x39, 0xA8) {
                vec![(0x39, 0xA8)]
            } else {
                vec![(base_g1.ad, base_g1.sr), (0x39, 0xA8)]
            }
        }
    };

    let mut note_opts = vec![harm_note];
    if !note_opts.contains(&0x00) {
        note_opts.push(0x00);
    }
    if !note_opts.contains(&0x0C) {
        note_opts.push(0x0C);
    }

    let mut out = Vec::with_capacity(32);
    for &(ad, sr) in &adsrs {
        for &w in &[0x11u8, 0x21, 0x41, 0x61] {
            for &wt_n in &note_opts {
                out.push(CrossSidCandGroup {
                    genome: make_clean_cross_genome_synced(
                        ad,
                        sr,
                        base_g1.gatetimer,
                        base_pt,
                        w,
                        wt_n,
                        ms,
                        base_g1,
                    ),
                    detune_cents: if wt_n == 0x00 { 5.0 } else { 0.0 },
                    role: 4,
                    filters: blue_filters.clone(),
                    cand_vols: &[2, 4, 7, 11, 15],
                });
            }
        }
    }

    if compass.blue_island_hz > 2500.0 {
        let mut noise_filters = Vec::with_capacity(8);
        for &c in &[target_cut, ((target_cut as i32) + 12).clamp(0x14, 0xE8) as u8] {
            for &res in &[2u8, 6, 10] {
                noise_filters.push(make_cross_filter(0xA0, c, res));
            }
        }
        noise_filters.push(make_cross_filter(0xC0, target_cut, 3));
        let (nad, nsr) = if compass.blue_island_phase == DiffPhase::Attack {
            (0x02, 0x03)
        } else {
            (0x18, 0xB8)
        };
        for &wt_n in &[0x00u8, 0x80 | 48, 0x80 | 68] {
            out.push(CrossSidCandGroup {
                genome: make_clean_cross_genome(
                    nad,
                    nsr,
                    base_g1.gatetimer,
                    base_pt,
                    0x81,
                    wt_n,
                    ms,
                ),
                detune_cents: 0.0,
                role: 4,
                filters: noise_filters.clone(),
                cand_vols: &[2, 3, 5, 8],
            });
        }
    }

    out
}

/// Signal-driven SF2 partial extractor: inspects the actual spectral residual between SF2 `ref_feats`
/// (`sust_fine_spec` + `tonal_pitch_st`) and the current SID layer mix `cand_feats` relative to each
/// sample's fundamental frequency `f0`, and emits bandpass/highpass Layer seeds tuned directly to the
/// dominant unmatched inharmonic/overtone frequencies of the loaded SF2 sample.
pub(super) fn build_sf2_inharmonic_peak_seeds(
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    cand_feats: &[AudioFeatures],
    base_g1: &SidGenome,
    multispeed: i32,
    sr: u32,
    is_6581: bool,
) -> Vec<CrossSidCandGroup> {
    let n = samples.len().min(ref_feats.len()).min(cand_feats.len());
    if n == 0 || sr < 8000 {
        return Vec::new();
    }

    let ms = multispeed.max(0);
    let base_pt = if base_g1.pt_init != 0 {
        base_g1.pt_init
    } else {
        0x0580
    };

    let fine_lo = 60.0f64;
    let fine_hi = (sr as f64 * 0.45).max(fine_lo * 2.0);
    let fine_log_span = (fine_hi / fine_lo).ln().max(1e-6);

    const MIN_ST: i32 = -60;
    const MAX_ST: i32 = 60;
    const SPAN_ST: usize = (MAX_ST - MIN_ST + 1) as usize;
    let mut scores = [0.0f64; SPAN_ST];
    let mut cents_num = [0.0f64; SPAN_ST];
    let mut fc_num = [0.0f64; SPAN_ST];
    let mut w_den = [0.0f64; SPAN_ST];

    for i in 0..n {
        let s = &samples[i];
        let rf = &ref_feats[i];
        let cf = &cand_feats[i];
        let f0 = 440.0f64 * 2.0f64.powf((s.midi_pitch as f64 - 69.0) / 12.0);
        if !f0.is_finite() || f0 < 20.0 {
            continue;
        }
        let dur_w = (s.gate_sec as f64).clamp(0.15, 2.0);

        if rf.tonal_pitch_st.is_finite() && rf.tonal_pitch_st.abs() >= 1.5 {
            let st = rf.tonal_pitch_st as f64;
            let st_i = st.round() as i32;
            if (MIN_ST..=MAX_ST).contains(&st_i) {
                let idx = (st_i - MIN_ST) as usize;
                let w = 0.6 * dur_w;
                let fc = f0 * 2.0f64.powf(st / 12.0);
                scores[idx] += w;
                cents_num[idx] += w * ((st - st_i as f64) * 100.0);
                fc_num[idx] += w * fc;
                w_den[idx] += w;
            }
        }

        for bi in 0..48usize {
            let r_lvl = rf.sust_fine_spec[bi] as f64;
            if r_lvl <= 0.25 {
                continue;
            }
            let deficit = (r_lvl - cf.sust_fine_spec[bi] as f64).max(0.0);
            if deficit <= 0.03 {
                continue;
            }
            let fc = fine_lo * (fine_log_span * ((bi as f64 + 0.5) / 48.0)).exp();
            if fc >= fine_hi {
                continue;
            }
            let st = 12.0 * (fc / f0).log2();
            let st_round = st.round() as i32;
            if !(MIN_ST..=MAX_ST).contains(&st_round) || st_round == 0 {
                continue;
            }
            let idx = (st_round - MIN_ST) as usize;
            // Prioritize non-octave partials while still capturing exact missing partials
            let non_oct_boost = if st_round.rem_euclid(12) != 0 { 1.35 } else { 0.95 };
            let w = deficit * (0.5 + r_lvl) * dur_w * non_oct_boost;
            scores[idx] += w;
            cents_num[idx] += w * ((st - st_round as f64) * 100.0);
            fc_num[idx] += w * fc;
            w_den[idx] += w;
        }
    }

    let mut ranked: Vec<(i32, f64)> = (MIN_ST..=MAX_ST)
        .filter(|&st| st != 0)
        .filter(|&st| {
            let idx = (st - MIN_ST) as usize;
            scores[idx] > 0.02 && w_den[idx] > 0.0
        })
        .map(|st| (st, scores[(st - MIN_ST) as usize]))
        .collect();
    ranked.sort_by(|a, b| b.1.total_cmp(&a.1));

    let mut chosen: Vec<(i32, f32, u8)> = Vec::with_capacity(5);
    for (st, _) in ranked {
        if chosen.iter().any(|&(c_st, _, _)| (c_st - st).abs() <= 1) {
            continue;
        }
        let idx = (st - MIN_ST) as usize;
        let w = w_den[idx].max(1e-9);
        let det = (cents_num[idx] / w).clamp(-12.0, 12.0) as f32;
        let peak_hz = (fc_num[idx] / w).clamp(40.0, 10000.0) as f32;
        let peak_cut = hz_to_gt2_cutoff_byte(peak_hz, is_6581);
        chosen.push((st, det, peak_cut));
        if chosen.len() >= 5 {
            break;
        }
    }

    let mut out = Vec::with_capacity(chosen.len() * 6);
    let (eff_ad, eff_sr) = effective_adsr(base_g1);
    let adsrs: [(u8, u8); 2] = [(eff_ad, eff_sr), (0x04, 0x06)];
    let (min_ref_p, max_ref_p) = sample_pitch_bounds(samples);
    for (st, det, peak_cut) in chosen {
        let (wt_n, det_total) = if st < 0 {
            let octs = (-st + 11) / 12;
            let rem = (st + octs * 12).clamp(0, 11) as u8;
            (rem, -1200.0 * (octs as f32) + det)
        } else {
            (st.clamp(1, 95) as u8, det)
        };
        let det_st = (det_total / 100.0).round() as i32;
        if (min_ref_p + det_st) < 12 || (max_ref_p + det_st + (wt_n as i32)) > 107 {
            continue;
        }
        let mut peak_filters = Vec::with_capacity(9);
        if st < 0 {
            peak_filters.push(FilterSpec::default());
            for &dc in &[-6i32, 6, 18] {
                let c = ((peak_cut as i32) + dc).clamp(0x14, 0xE8) as u8;
                peak_filters.push(make_cross_filter(0x90, c, 2));
            }
        } else {
            for &dc in &[-8i32, 0, 8] {
                let c = ((peak_cut as i32) + dc).clamp(0x14, 0xE8) as u8;
                for &res in &[6u8, 11] {
                    peak_filters.push(make_cross_filter(0xA0, c, res));
                }
                peak_filters.push(make_cross_filter(0xC0, c, 8));
            }
        }
        for &(ad, sr_b) in &adsrs {
            for &w in &[0x11u8, 0x41] {
                out.push(CrossSidCandGroup {
                    genome: make_clean_cross_genome_synced(
                        ad,
                        sr_b,
                        base_g1.gatetimer,
                        base_pt,
                        w,
                        wt_n,
                        ms,
                        base_g1,
                    ),
                    detune_cents: det_total,
                    role: 4,
                    filters: peak_filters.clone(),
                    cand_vols: &[3, 6, 10, 15],
                });
            }
        }
    }

    // Dual-pitch / inharmonic peak pair seeding directly from reference FFT peaks (no RingMod/Sync bits)
    if let Some(dp) = extract_top2_non_octave_peaks(ref_feats, samples, sr) {
        const VOLS_LO: &[u8] = &[2, 4, 6];
        const VOLS_MID: &[u8] = &[5, 8, 11];
        const VOLS_HI: &[u8] = &[9, 12, 15];
        let cand_vols: &'static [u8] = if dp.d418_vol <= 5 {
            VOLS_LO
        } else if dp.d418_vol <= 10 {
            VOLS_MID
        } else {
            VOLS_HI
        };
        let (eff_ad_dp, eff_sr_dp) = effective_adsr(base_g1);
        let (dp_ad, dp_sr) = if dp.is_percussive_decay {
            (0x03u8, 0x06u8)
        } else {
            (eff_ad_dp, eff_sr_dp)
        };
        let push_peak_group = |out_v: &mut Vec<CrossSidCandGroup>,
                               st_f: f64,
                               fc_hz: f64,
                               ad_b: u8,
                               sr_b: u8,
                               vols: &'static [u8],
                               is_carrier: bool| {
            let st_r = st_f.round() as i32;
            let det = ((st_f - st_r as f64) * 100.0).clamp(-35.0, 35.0) as f32;
            let (wt_n, det_total) = if st_r < 0 {
                let octs = (-st_r + 11) / 12;
                let rem = (st_r + octs * 12).clamp(0, 11) as u8;
                (rem, -1200.0 * (octs as f32) + det)
            } else {
                (st_r.clamp(0, 95) as u8, det)
            };
            let det_st = (det_total / 100.0).round() as i32;
            if (min_ref_p + det_st) < 12 || (max_ref_p + det_st + (wt_n as i32)) > 107 {
                return;
            }
            let peak_cut = hz_to_gt2_cutoff_byte(fc_hz.clamp(40.0, 10000.0) as f32, is_6581);
            let mut flts = Vec::with_capacity(6);
            if is_carrier {
                flts.push(FilterSpec::default());
                flts.push(make_cross_filter(0x90, ((peak_cut as i32) + 12).clamp(0x14, 0xE8) as u8, 2));
            } else {
                for &dc in &[-6i32, 0, 6] {
                    let c = ((peak_cut as i32) + dc).clamp(0x14, 0xE8) as u8;
                    flts.push(make_cross_filter(0xA0, c, 9));
                }
                flts.push(make_cross_filter(0xC0, peak_cut, 6));
            }
            let waves: &[u8] = if is_carrier { &[0x11] } else { &[0x11, 0x41] };
            for &w in waves {
                out_v.push(CrossSidCandGroup {
                    genome: make_clean_cross_genome_synced(
                        ad_b,
                        sr_b,
                        base_g1.gatetimer,
                        base_pt,
                        w,
                        wt_n,
                        ms,
                        base_g1,
                    ),
                    detune_cents: det_total,
                    role: 4,
                    filters: flts.clone(),
                    cand_vols: vols,
                });
            }
        };
        if dp.f1_st.abs() >= 1.5 {
            push_peak_group(&mut out, dp.f1_st, dp.f1_hz, eff_ad_dp, eff_sr_dp, VOLS_HI, true);
        }
        push_peak_group(&mut out, dp.f2_st, dp.f2_hz, dp_ad, dp_sr, cand_vols, false);
    }

    out
}

#[derive(Clone, Copy, Debug)]
struct DualPeakProfile {
    f1_st: f64,
    f1_hz: f64,
    f2_st: f64,
    f2_hz: f64,
    #[allow(dead_code)]
    amp_ratio: f64,
    d418_vol: u8,
    is_percussive_decay: bool,
}

/// Extracts the top-2 distinct non-octave / non-low-harmonic prominent peaks `(f1, f2)`
/// directly from the native 48-bin log-frequency `sust_fine_spec` grid (zero sparse-rebinning artifacts!)
/// plus relative `$D418` volume ratio and decay character.
fn extract_top2_non_octave_peaks(
    ref_feats: &[AudioFeatures],
    samples: &[NoteSample],
    sr: u32,
) -> Option<DualPeakProfile> {
    let n = ref_feats.len().min(samples.len());
    if n == 0 || sr < 8000 {
        return None;
    }
    let fine_lo = 60.0f64;
    let fine_hi = (sr as f64 * 0.45).max(fine_lo * 2.0);
    let fine_log_span = (fine_hi / fine_lo).ln().max(1e-6);

    let bin_center_hz = |bi: usize| -> f64 {
        fine_lo * (fine_log_span * ((bi as f64 + 0.5) / 48.0)).exp()
    };

    // Average normalized linear power in the native 48-bin log grid relative to each sample's f0
    let mut bin_pow = [0.0f64; 48];
    let mut f0_log_sum = 0.0f64;
    let mut tot_w = 0.0f64;
    let mut erb_early = [0.0f64; 24];
    let mut erb_late = [0.0f64; 24];

    for i in 0..n {
        let rf = &ref_feats[i];
        let s = &samples[i];
        let f0 = 440.0f64 * 2.0f64.powf((s.midi_pitch as f64 - 69.0) / 12.0);
        if !f0.is_finite() || f0 < 20.0 {
            continue;
        }
        let dur_w = (s.gate_sec as f64).clamp(0.15, 2.0);
        tot_w += dur_w;
        f0_log_sum += dur_w * f0.ln();
        for b in 0..24usize {
            erb_early[b] += (rf.sust_erb_early[b].max(0.0) as f64) * dur_w;
            erb_late[b] += (rf.sust_erb_late[b].max(0.0) as f64) * dur_w;
        }
        for (bi, &v_f32) in rf.sust_fine_spec.iter().enumerate() {
            let v = v_f32 as f64;
            if v <= 0.04 {
                continue;
            }
            bin_pow[bi] += dur_w * 10.0f64.powf((v - 1.0) * 5.0);
        }
    }
    if tot_w <= 1e-6 {
        return None;
    }
    let f0_ref = (f0_log_sum / tot_w).exp();
    for p in &mut bin_pow {
        *p /= tot_w;
    }

    // Find true local maxima directly on the 48-bin spectrum (with parabolic log-frequency interpolation)
    let mut peaks: Vec<(usize, f64, f64, f64)> = Vec::new(); // (bin, peak_pow, st, hz)
    for bi in 0..48usize {
        let p = bin_pow[bi];
        if p <= 1e-4 {
            continue;
        }
        let left_ok = bi == 0 || p >= bin_pow[bi - 1];
        let right_ok = bi == 47 || p >= bin_pow[bi + 1];
        if !left_ok || !right_ok {
            continue;
        }
        let delta = if bi > 0 && bi < 47 {
            let l0 = (bin_pow[bi - 1].max(1e-12)).ln();
            let l1 = p.max(1e-12).ln();
            let l2 = (bin_pow[bi + 1].max(1e-12)).ln();
            let denom = l0 - 2.0 * l1 + l2;
            if denom.abs() > 1e-6 {
                (0.5 * (l0 - l2) / denom).clamp(-0.5, 0.5)
            } else {
                0.0
            }
        } else {
            0.0
        };
        let hz = (fine_lo * (fine_log_span * ((bi as f64 + 0.5 + delta) / 48.0)).exp())
            .clamp(40.0, fine_hi);
        let st = 12.0 * (hz / f0_ref).log2();
        if (-48.0..=60.0).contains(&st) {
            peaks.push((bi, p, st, hz));
        }
    }
    if peaks.len() < 2 {
        return None;
    }
    peaks.sort_by(|a, b| b.1.total_cmp(&a.1));

    let _ = bin_center_hz;
    let (bi1, p1, st1, hz1) = peaks[0];
    let mut best_p2: Option<(f64, f64, f64)> = None;
    for &(bi2, p2, st2, hz2) in &peaks[1..] {
        let dist = (st2 - st1).abs();
        if dist < 2.5 || bi1.abs_diff(bi2) < 2 {
            continue;
        }
        // Require a real spectral valley (>= 3.5 dB dip) between the two peaks
        let lo = bi1.min(bi2) + 1;
        let hi = bi1.max(bi2);
        let min_valley = bin_pow[lo..hi].iter().copied().fold(f64::INFINITY, f64::min);
        if min_valley > p2 * 0.45 {
            continue;
        }
        // Reject exact octaves (mod 12 near 0 or 12).
        let oct_mod = dist.rem_euclid(12.0);
        if !(1.5..=10.5).contains(&oct_mod) {
            continue;
        }
        // Reject pure low integer harmonic ratios (2x, 3x, 4x, 5x within +/-35 cents)
        let ratio = (hz2 / hz1).max(hz1 / hz2);
        let is_low_harm = [2.0f64, 3.0, 4.0, 5.0]
            .iter()
            .any(|&h| (1200.0 * (ratio / h).log2()).abs() < 35.0);
        if is_low_harm {
            continue;
        }
        let amp_ratio = (p2 / p1).sqrt();
        if amp_ratio >= 0.20 {
            best_p2 = Some((p2, st2, hz2));
            break;
        }
    }

    let (p2, st2, hz2) = best_p2?;
    let amp_ratio = (p2 / p1).sqrt().clamp(0.0, 1.0);
    let d418_vol = (15.0 * amp_ratio).round().clamp(3.0, 15.0) as u8;

    // Estimate whether the secondary peak decays faster than sustain (percussive bell partial).
    let edges = &crate::sid_model::ERB_BAND_EDGES;
    let mut f2_band = 0usize;
    for b in 0..24usize {
        if hz2 >= edges[b] && hz2 <= edges[b + 1] {
            f2_band = b;
            break;
        }
    }
    let e_early = erb_early[f2_band] / tot_w;
    let e_late = erb_late[f2_band] / tot_w;
    let is_percussive_decay = e_early > 0.15 && e_late < e_early * 0.55;

    Some(DualPeakProfile {
        f1_st: st1,
        f1_hz: hz1,
        f2_st: st2,
        f2_hz: hz2,
        amp_ratio,
        d418_vol,
        is_percussive_decay,
    })
}

/// Computes dynamic `filt_env_*` and 2-stage GT2 `ft_len` filter-sweep specs directly
/// from the weighted spectral-centroid trajectory (`att_centroid` -> `early_centroid` -> `sust_centroid`),
/// scaled physically by `ms_scale`.
fn build_signal_filter_sweep_specs(
    ref_feats: &[AudioFeatures],
    samples: &[NoteSample],
    multispeed: i32,
    is_6581: bool,
    mode: u8,
    res: u8,
) -> Vec<FilterSpec> {
    let n = ref_feats.len().min(samples.len());
    if n == 0 {
        return Vec::new();
    }
    let ms = multispeed.max(0);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let eff_fps = crate::sid_model::PAL_FPS * ms_scale;
    let cut_floor: u8 = if is_6581 { 0x34 } else { 0x04 };

    let mut att_hz_log_sum = 0.0f64;
    let mut early_hz_log_sum = 0.0f64;
    let mut sust_hz_log_sum = 0.0f64;
    let mut drop_sum = 0.0f64;
    let mut gate_sum = 0.0f64;
    for i in 0..n {
        let rf = &ref_feats[i];
        let s = &samples[i];
        let f0 = crate::sid_model::midi_pitch_to_hz(s.midi_pitch);
        att_hz_log_sum += (f0 * 2.0f64.powf(rf.att_centroid.clamp(-1.0, 6.0) as f64)).ln();
        early_hz_log_sum += (f0 * 2.0f64.powf(rf.early_centroid.clamp(-1.0, 6.0) as f64)).ln();
        sust_hz_log_sum += (f0 * 2.0f64.powf(rf.sust_centroid.clamp(-1.0, 6.0) as f64)).ln();
        drop_sum += rf.centroid_drop as f64;
        gate_sum += (s.gate_sec as f64).max(0.08);
    }
    let inv_n = 1.0 / (n as f64);
    let avg_drop = drop_sum * inv_n;
    if avg_drop < 0.45 {
        return Vec::new();
    }
    let att_hz = (att_hz_log_sum * inv_n).exp().clamp(80.0, 11000.0) as f32;
    let early_hz = (early_hz_log_sum * inv_n).exp().clamp(70.0, 10500.0) as f32;
    let sust_hz = (sust_hz_log_sum * inv_n).exp().clamp(60.0, 10000.0) as f32;
    let cut_start = hz_to_gt2_cutoff_byte(att_hz, is_6581).clamp(cut_floor, 0xF8);
    let cut_early = hz_to_gt2_cutoff_byte(early_hz, is_6581).clamp(cut_floor, 0xF8);
    let cut_end = hz_to_gt2_cutoff_byte(sust_hz, is_6581).clamp(cut_floor, 0xF0);
    if cut_start <= cut_end.saturating_add(8) {
        return Vec::new();
    }

    let avg_gate_sec = gate_sum * inv_n;
    let sweep_sec = (avg_gate_sec * 0.60).clamp(0.04, 0.80);
    let ticks = (sweep_sec * eff_fps).round().clamp(2.0, 127.0) as u8;
    let step_i = (((cut_end as i32) - (cut_start as i32)) / (ticks as i32)).clamp(-127, -1) as i8;

    let mut out = Vec::with_capacity(2);
    out.push(FilterSpec {
        filt_enabled: 1,
        filt_mode: mode,
        filt_cutoff: cut_end,
        filt_res: res & 0x0F,
        filt_voice_mask: 0x07,
        filt_env_start: cut_start,
        filt_env_ticks: ticks,
        filt_env_step: step_i,
        ..FilterSpec::default()
    });

    // When the centroid drop is strongly two-stage (fast initial drop >= 55% of total),
    // also emit a true GT2 `ft_len = 6` filter table with exact keytrack-safe `0x00` rows.
    let drop_total = (cut_start as i32) - (cut_end as i32);
    let drop_early = (cut_start as i32) - (cut_early as i32);
    if drop_early >= 6 && drop_early * 100 >= drop_total * 55 && cut_early >= cut_end {
        let t1 = ((sweep_sec * 0.30) * eff_fps).round().clamp(1.0, 64.0) as u8;
        let t2 = ((sweep_sec * 0.70) * eff_fps).round().clamp(2.0, 96.0) as u8;
        let s1 = (((cut_early as i32) - (cut_start as i32)) / (t1 as i32)).clamp(-127, -1) as i8;
        let s2 = if cut_early > cut_end {
            (((cut_end as i32) - (cut_early as i32)) / (t2 as i32)).clamp(-127, -1) as i8
        } else {
            0i8
        };
        let mut ft_l = [0u8; 16];
        let mut ft_r = [0u8; 16];
        ft_l[0] = 0x80 | (mode & 0x70);
        ft_r[0] = ((res & 0x0F) << 4) | 0x07;
        ft_l[1] = 0x00;
        ft_r[1] = cut_start;
        ft_l[2] = t1 & 0x7F;
        ft_r[2] = s1 as u8;
        ft_l[3] = t2 & 0x7F;
        ft_r[3] = s2 as u8;
        ft_l[4] = 0x00;
        ft_r[4] = cut_end;
        ft_l[5] = 0xFF;
        ft_r[5] = 0x00;
        out.push(FilterSpec {
            filt_enabled: 1,
            filt_mode: mode,
            filt_cutoff: cut_end,
            filt_res: res & 0x0F,
            filt_voice_mask: 0x07,
            ft_len: 6,
            ft_loop: -1,
            ft_l,
            ft_r,
            ..FilterSpec::default()
        });
    }

    out
}

#[cfg(test)]
mod issue66_cross_sid_tests {
    use super::*;
    use crate::loss::compute_audio_features;
    use std::f64::consts::TAU;

    fn render_bell_dual_peak_wav(sr: u32, dur_sec: f64, f1: f64, f2: f64, amp2: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let t = (i as f64) / (sr as f64);
            let env1 = (-t / 0.45).exp();
            let env2 = (-t / 0.28).exp();
            let s = (TAU * f1 * t).sin() * env1 + amp2 * (TAU * f2 * t).sin() * env2;
            out.push((s * 0.55) as f32);
        }
        out
    }

    fn render_steady_sine_wav(sr: u32, dur_sec: f64, f1: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        (0..n)
            .map(|i| ((TAU * f1 * (i as f64) / (sr as f64)).sin() * 0.6) as f32)
            .collect()
    }

    fn render_centroid_drop_wav(sr: u32, dur_sec: f64, f0: f64) -> Vec<f32> {
        let n = (sr as f64 * dur_sec).round() as usize;
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let t = (i as f64) / (sr as f64);
            let bright = (-t / 0.05).exp();
            let mut s = (TAU * f0 * t).sin();
            for h in 2..=8 {
                s += (bright.powf(0.6) / (h as f64)) * (TAU * (h as f64) * f0 * t).sin();
            }
            out.push((s * 0.45) as f32);
        }
        out
    }

    #[test]
    fn test_dual_peak_inharmonic_detection_and_no_ringmod() {
        let sr = 48_000u32;
        let sample = [NoteSample { midi_pitch: 60, gate_sec: 0.45, velocity_dyn: 1.0 }];
        // Non-octave inharmonic bell: C4 (261.63 Hz) + ~2.756x partial (~721 Hz) at 0.55 amplitude
        let bell_wav = render_bell_dual_peak_wav(sr, 0.50, 261.63, 721.0, 0.55);
        let bell_feat = compute_audio_features(&bell_wav, sr, 60, Some(0.45), 0.0);
        let dp = extract_top2_non_octave_peaks(std::slice::from_ref(&bell_feat), &sample, sr)
            .expect("non-octave dual-peak bell must trigger dual-peak profile");
        assert!((dp.f2_hz - 721.0).abs() < 120.0 || (dp.f1_hz - 721.0).abs() < 120.0, "got {dp:?}");
        assert!(dp.d418_vol >= 4 && dp.d418_vol <= 15);

        // Verify cross_sid seeds never set RingMod (0x04) or Hard-Sync (0x02) bits
        let mut zero_feat = bell_feat.clone();
        zero_feat.sust_fine_spec = [0.0; 48];
        let base_g1 = SidGenome::default();
        let groups = build_sf2_inharmonic_peak_seeds(
            &sample,
            &[bell_feat],
            &[zero_feat],
            &base_g1,
            2,
            sr,
            false,
        );
        assert!(!groups.is_empty());
        for grp in &groups {
            for &w in grp.genome.wt_wave.iter().take((grp.genome.wt_len as usize).min(16)) {
                if (0x10..0xF0).contains(&w) {
                    assert_eq!(w & 0x06, 0, "cross_sid seed must not set RM/Sync bits: {w:#04X}");
                }
            }
        }

        // Clean steady sine must NOT trigger dual-peak non-octave extraction
        let sine_wav = render_steady_sine_wav(sr, 0.50, 261.63);
        let sine_feat = compute_audio_features(&sine_wav, sr, 60, Some(0.45), 0.0);
        assert!(extract_top2_non_octave_peaks(&[sine_feat], &sample, sr).is_none());
    }

    #[test]
    fn test_signal_filter_sweep_and_ft_len_scaling() {
        let sr = 48_000u32;
        let sample = [NoteSample { midi_pitch: 60, gate_sec: 0.45, velocity_dyn: 1.0 }];

        let drop_wav = render_centroid_drop_wav(sr, 0.50, 261.63);
        let drop_feat = compute_audio_features(&drop_wav, sr, 60, Some(0.45), 0.0);
        let sw_1x = build_signal_filter_sweep_specs(std::slice::from_ref(&drop_feat), &sample, 1, false, 0x90, 4);
        let sw_4x = build_signal_filter_sweep_specs(&[drop_feat], &sample, 4, false, 0x90, 4);
        assert!(!sw_1x.is_empty(), "downward centroid drop must emit dynamic filter sweep");
        assert!(sw_1x[0].filt_env_ticks > 0 && sw_1x[0].filt_env_step < 0);
        assert!(
            sw_4x[0].filt_env_ticks >= sw_1x[0].filt_env_ticks * 2,
            "4x tick count must scale proportionally vs 1x"
        );

        let sine_wav = render_steady_sine_wav(sr, 0.50, 261.63);
        let sine_feat = compute_audio_features(&sine_wav, sr, 60, Some(0.45), 0.0);
        assert!(build_signal_filter_sweep_specs(&[sine_feat], &sample, 1, false, 0x90, 4).is_empty());
    }
}
