use super::*;

// Cross-SID 2-Voice and 3-Voice Multi-Filter Optimizer
// (Sequential Residual Layering + Alternating Block-Coordinate Polish)
// ============================================================================

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct CrossSidVariantsResult {
    pub has_cross_2v: u8,
    pub has_cross_3v: u8,
    pub _pad0: u16,
    pub cross_2v_loss: f32,
    pub cross_2v_genomes: [SidGenome; 2],
    pub cross_2v_filters: [FilterSpec; 2],
    pub cross_3v_loss: f32,
    pub cross_3v_genomes: [SidGenome; 3],
    pub cross_3v_filters: [FilterSpec; 3],
    pub cross_2v_detune_cents: [f32; 2],
    pub cross_3v_detune_cents: [f32; 3],
    pub cross_2v_layer_vol: [u8; 2],
    pub cross_3v_layer_vol: [u8; 3],
    pub _pad_vol: [u8; 3],
}

const _: () = assert!(std::mem::size_of::<CrossSidVariantsResult>() == 828);

impl Default for CrossSidVariantsResult {
    fn default() -> Self {
        Self {
            has_cross_2v: 0,
            has_cross_3v: 0,
            _pad0: 0,
            cross_2v_loss: 0.0,
            cross_2v_genomes: [SidGenome::default(); 2],
            cross_2v_filters: [FilterSpec::default(); 2],
            cross_3v_loss: 0.0,
            cross_3v_genomes: [SidGenome::default(); 3],
            cross_3v_filters: [FilterSpec::default(); 3],
            cross_2v_detune_cents: [0.0, 0.0],
            cross_3v_detune_cents: [0.0, 0.0, 0.0],
            cross_2v_layer_vol: [15, 15],
            cross_3v_layer_vol: [15, 15, 15],
            _pad_vol: [0; 3],
        }
    }
}


#[derive(Clone)]
pub(super) struct CrossSidCandGroup {
    pub(super) genome: SidGenome,
    pub(super) detune_cents: f32,
    pub(super) role: u8,
    pub(super) filters: Vec<FilterSpec>,
    pub(super) cand_vols: &'static [u8],
}

pub(super) fn build_cross_sid_candidate_library(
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
                let mut g = SidGenome::default();
                g.ad = ad;
                g.sr = sr; // S == 0
                g.gatetimer = base_g1.gatetimer;
                g.firstwave = 0xFF;
                g.role_ch = 0;
                g.pt_init = base_pt;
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
            let mut g = SidGenome::default();
            g.ad = ad;
            g.sr = sr;
            g.gatetimer = base_g1.gatetimer;
            g.firstwave = 0xFF;
            g.role_ch = 0;
            g.pt_init = base_pt;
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
                    let mut g = SidGenome::default();
                    g.ad = ad;
                    g.sr = sr;
                    g.gatetimer = base_g1.gatetimer;
                    g.firstwave = 0xFF;
                    g.role_ch = 0;
                    g.pt_init = base_pt;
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
        let mut g = SidGenome::default();
        g.ad = base_g1.ad;
        g.sr = base_g1.sr;
        g.gatetimer = base_g1.gatetimer;
        g.firstwave = 0xFF;
        g.role_ch = 0;
        g.pt_init = pw;
        g.pt_lfo_speed = if w == 0x41 { 4 } else { 0 };
        g.pt_lfo_ticks = if w == 0x41 { 28 } else { 0 };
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
                let mut g = SidGenome::default();
                g.ad = ad;
                g.sr = sr;
                g.gatetimer = base_g1.gatetimer;
                g.firstwave = 0xFF;
                g.role_ch = 0;
                g.pt_init = 0x0400;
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
    let mut g_sweep_up = SidGenome::default();
    g_sweep_up.ad = 0x04;
    g_sweep_up.sr = 0x86;
    g_sweep_up.gatetimer = base_g1.gatetimer;
    g_sweep_up.firstwave = 0xFF;
    g_sweep_up.pt_init = base_pt;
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
        for f in 0..early_end {
            if rf.rms[f] > early_peak {
                early_peak = rf.rms[f];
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
        for f in (peak_idx + 1)..search_start {
            pre_dip = pre_dip.min(rf.rms[f]);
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

#[inline]
#[allow(dead_code)]
pub(super) fn ref_has_secondary_attack_or_swell(ref_feats: &[AudioFeatures]) -> bool {
    for rf in ref_feats {
        if rf.rms.is_empty() {
            continue;
        }
        // Late swell peak after frames 0..1
        if rf.rise_frame >= 2
            && rf.rise_frame < rf.rms.len()
            && rf.rms[0] < rf.rms[rf.rise_frame] * 0.75
        {
            return true;
        }
        // Secondary attack / double-strike dip-then-rise in frames 2..min(gate_frames, 10)
        let check_end = rf.gate_frames.min(10).min(rf.rms.len());
        let mut seen_initial_peak = rf.rms[0] >= 0.20;
        for f in 2..check_end {
            if rf.rms[f - 1] >= 0.20 && rf.rms[f - 1] > rf.rms[0] * 0.5 {
                seen_initial_peak = true;
            }
            if seen_initial_peak && rf.rms[f] >= 0.25 && rf.rms[f] > rf.rms[f - 1] * 1.15 {
                return true;
            }
        }
    }
    false
}

#[allow(clippy::too_many_arguments)]
pub(super) fn polish_cross_sid_layer(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_detune: f32,
    init_vol: u8,
    init_l: f32,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    polish_cross_sid_layer_capped(
        init_g, init_f, init_detune, init_vol, init_l,
        fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum,
        primary_g1_if_fixed, allow_ringmod_sync, allow_detune,
        samples, ref_feats, multispeed, brightness, renderer, opts, None,
    )
}

fn build_cross_sid_filter_cands(best_f: &FilterSpec, active_mask: u8) -> Vec<(usize, FilterSpec)> {
    let mut f_tagged: Vec<(usize, FilterSpec)> = Vec::with_capacity(64);
    let mut seen_f: HashSet<Option<FilterCacheKey>> = HashSet::new();
    let mut push_f = |ax: usize, f: FilterSpec| {
        let k = filter_cache_key(&f);
        if seen_f.insert(k) {
            f_tagged.push((ax, f));
        }
    };
    if best_f.filt_enabled != 0 {
        for &mode in &[0x90u8, 0xA0, 0xC0, 0xB0] {
            if mode != best_f.filt_mode {
                let mut f = *best_f;
                f.filt_mode = mode;
                f.filt_voice_mask = active_mask;
                push_f(0, f);
            }
        }
        let mut dry_f = *best_f;
        dry_f.filt_enabled = 0;
        push_f(0, dry_f);

        for &dc in &[-32i32, -24, -16, -12, -8, -6, -4, -3, -2, 2, 3, 4, 6, 8, 12, 16, 24, 32] {
            let mut f = *best_f;
            f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
            push_f(1, f);
        }
        let kt = best_f.filt_res & 0xF0;
        for r in 0u8..=15u8 {
            let cand_res = kt | (r & 0x0F);
            if cand_res != best_f.filt_res {
                let mut f = *best_f;
                f.filt_res = cand_res;
                push_f(2, f);
            }
        }
        if best_f.filt_env_ticks > 0 {
            for ds in [-24i32, -12, 12, 24] {
                let mut f = *best_f;
                f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x10, 0xF8) as u8;
                push_f(3, f);
            }
            for &step in &[-14i8, -11, -8, -5, -3, 3, 6, 10] {
                let mut f = *best_f;
                f.filt_env_step = step;
                push_f(3, f);
            }
            for &ticks in &[8u8, 14, 20, 28] {
                let mut f = *best_f;
                f.filt_env_ticks = ticks;
                push_f(3, f);
            }
            let mut f_no_env = *best_f;
            f_no_env.filt_env_ticks = 0;
            f_no_env.filt_env_start = 0;
            f_no_env.filt_env_step = 0;
            push_f(3, f_no_env);
        } else if (best_f.filt_mode & 0x10) != 0 {
            for &start_c in &[0xA0u8, 0xD0] {
                for &step in &[-6i8, -10] {
                    let mut f = *best_f;
                    f.filt_env_start = start_c;
                    f.filt_env_ticks = 14;
                    f.filt_env_step = step;
                    push_f(3, f);
                }
            }
        }
    } else {
        for &mode in &[0x90u8, 0xA0, 0xC0] {
            for &cut in &[0x38u8, 0x60, 0x90] {
                push_f(
                    0,
                    FilterSpec {
                        filt_enabled: 1,
                        filt_mode: mode,
                        filt_cutoff: cut,
                        filt_res: 2,
                        filt_voice_mask: active_mask,
                        ..FilterSpec::default()
                    },
                );
            }
        }
    }
    f_tagged
}

fn build_cross_sid_genome_cands(
    best_g: &SidGenome,
    best_detune: f32,
    ms: i32,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    has_primary_g1: bool,
) -> Vec<(usize, SidGenome, f32)> {
    let mut g_cands: Vec<(usize, SidGenome, f32)> = Vec::with_capacity(140);
    let base_a = ((best_g.ad >> 4) & 0x0F) as i32;
    let base_d = (best_g.ad & 0x0F) as i32;
    let base_s = ((best_g.sr >> 4) & 0x0F) as i32;
    let base_r = (best_g.sr & 0x0F) as i32;
    for da in -2i32..=2 {
        for dd in -2i32..=2 {
            if da == 0 && dd == 0 {
                continue;
            }
            let mut c = *best_g;
            c.ad = (((base_a + da).clamp(0, 11) as u8) << 4)
                | ((base_d + dd).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut c, ms);
            clamp_cmd_setsr_invariant(&mut c);
            g_cands.push((0, c, best_detune));
        }
    }
    for ds in -2i32..=2 {
        if ds == 0 {
            continue;
        }
        let mut c = *best_g;
        c.sr = (((base_s + ds).clamp(0, 15) as u8) << 4) | (base_r as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        g_cands.push((0, c, best_detune));
    }
    let cur_s = best_g.sr & 0xF0;
    for dr in -2i32..=2 {
        if dr == 0 {
            continue;
        }
        let mut c = *best_g;
        c.sr = cur_s | ((base_r + dr).clamp(0, 15) as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        g_cands.push((1, c, best_detune));
    }
    if genome_uses_pulse(best_g) {
        for &dpw in &[-192i32, -96, -64, -32, -16, -8, 8, 16, 32, 64, 96, 192] {
            let mut c = *best_g;
            c.pt_init = ((c.pt_init as i32) + dpw).clamp(0x0040, 0x0FC0) as u16;
            sanitize_pulsetable(&mut c);
            g_cands.push((2, c, best_detune));
        }
        for &spd in &[0u8, 2, 4, 8] {
            let mut c = *best_g;
            c.pt_lfo_speed = spd;
            c.pt_lfo_ticks = if spd > 0 && c.pt_lfo_ticks == 0 {
                28
            } else {
                c.pt_lfo_ticks
            };
            sanitize_pulsetable(&mut c);
            g_cands.push((3, c, best_detune));
        }
    }
    if best_g.wt_len == 1 {
        let cur_w = best_g.wt_wave[0];
        let cur_n = best_g.wt_note[0];
        if (cur_w & 0x80) != 0 {
            for &n_off in &[0x00u8, 0x80 | 36, 0x80 | 48, 0x80 | 58, 0x80 | 68, 0x80 | 78] {
                if n_off != cur_n {
                    let mut c = *best_g;
                    c.wt_note[0] = n_off;
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    g_cands.push((4, c, best_detune));
                }
            }
        } else if allow_ringmod_sync && (cur_w & 0x06) != 0 {
            for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
                let mut c = *best_g;
                c.ring_mod_ratio =
                    (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
                g_cands.push((4, c, best_detune));
            }
            for &n_off in &[0x00u8, 0x0C] {
                if n_off != cur_n {
                    let mut c = *best_g;
                    c.wt_note[0] = n_off;
                    g_cands.push((4, c, best_detune));
                }
            }
        } else {
            for &w in &[0x11u8, 0x21, 0x41, 0x51, 0x61] {
                for &n_off in &[0x00u8, 0x0C, 0x13, 0x18] {
                    if w == cur_w && n_off == cur_n {
                        continue;
                    }
                    let mut c = *best_g;
                    c.wt_wave[0] = w;
                    c.wt_note[0] = n_off;
                    sanitize_pulsetable(&mut c);
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    g_cands.push((4, c, best_detune));
                }
            }
        }
    }
    if allow_detune {
        for &d in &[-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0] {
            if (d - best_detune).abs() > 1e-3 {
                g_cands.push((5, *best_g, d));
            }
        }
    }
    if has_primary_g1 {
        for d in 1u8..=3u8 {
            g_cands.push((6, with_silent_delay(best_g, d), best_detune));
        }
    }
    g_cands
}

fn build_cross_sid_follow_cands(
    best_g: &SidGenome,
    best_detune: f32,
    g_best_g: &SidGenome,
    g_best_det: f32,
    axis_best: &[(f32, Option<(SidGenome, f32)>); 7],
    ms: i32,
) -> Vec<(usize, SidGenome, f32)> {
    let mut follow_cands: Vec<(usize, SidGenome, f32)> = Vec::new();
    if let Some((dg, ddet)) = axis_best[6].1 {
        if (dg, ddet) == (*g_best_g, g_best_det) {
            let d_a = (dg.ad >> 4) & 0x0F;
            let d_d = dg.ad & 0x0F;
            for dd in [-2i32, -1, 1, 2] {
                let mut cg = dg;
                cg.ad = (d_a << 4) | (((d_d as i32) + dd).clamp(0, 15) as u8);
                enforce_nohr_noise_invariant(&mut cg, ms);
                clamp_cmd_setsr_invariant(&mut cg);
                follow_cands.push((6, cg, ddet));
            }
        }
    }
    let mut combo_g = *best_g;
    let mut combo_det = best_detune;
    if let Some((g, _)) = axis_best[0].1 {
        combo_g.ad = g.ad;
        combo_g.sr = (g.sr & 0xF0) | (combo_g.sr & 0x0F);
    }
    if let Some((g, _)) = axis_best[1].1 {
        combo_g.sr = (combo_g.sr & 0xF0) | (g.sr & 0x0F);
    }
    if let Some((g, _)) = axis_best[2].1 {
        combo_g.pt_init = g.pt_init;
    }
    if let Some((g, _)) = axis_best[3].1 {
        combo_g.pt_lfo_speed = g.pt_lfo_speed;
        combo_g.pt_lfo_ticks = g.pt_lfo_ticks;
    }
    if let Some((_, det)) = axis_best[5].1 {
        combo_det = det;
    }
    sanitize_pulsetable(&mut combo_g);
    enforce_nohr_noise_invariant(&mut combo_g, ms);
    clamp_cmd_setsr_invariant(&mut combo_g);
    if combo_g != *best_g || (combo_det - best_detune).abs() > 1e-3 {
        follow_cands.push((0, combo_g, combo_det));
    }
    if let Some((wf_g, _)) = axis_best[4].1 {
        let mut combo_wf = combo_g;
        combo_wf.wt_len = wf_g.wt_len;
        combo_wf.wt_loop = wf_g.wt_loop;
        combo_wf.wt_wave = wf_g.wt_wave;
        combo_wf.wt_note = wf_g.wt_note;
        combo_wf.ring_mod_ratio = wf_g.ring_mod_ratio;
        sanitize_pulsetable(&mut combo_wf);
        enforce_nohr_noise_invariant(&mut combo_wf, ms);
        clamp_cmd_setsr_invariant(&mut combo_wf);
        if combo_wf != combo_g {
            follow_cands.push((4, combo_wf, combo_det));
        }
    }
    if follow_cands.len() == 1 {
        let (ax, cg, det) = follow_cands[0];
        let base_d = (cg.ad & 0x0F) as i32;
        let base_a = (cg.ad >> 4) & 0x0F;
        for dd in [-1i32, 1] {
            let mut nb = cg;
            nb.ad = (base_a << 4) | ((base_d + dd).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut nb, ms);
            clamp_cmd_setsr_invariant(&mut nb);
            follow_cands.push((ax, nb, det));
        }
    }
    follow_cands
}

fn dedup_cross_sid_gd_cands(
    cands_in: Vec<(usize, SidGenome, f32)>,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    multispeed: i32,
) -> Vec<(usize, SidGenome, f32)> {
    let mut clean: Vec<(usize, SidGenome, f32)> = Vec::with_capacity(cands_in.len());
    let mut seen_gd: HashSet<(GenomeCacheKey, i32)> = HashSet::new();
    for (ax, mut cg, det) in cands_in {
        if !allow_ringmod_sync {
            strip_ringmod_sync_bits(&mut cg);
        }
        let det_use = if allow_detune { det } else { 0.0 };
        let k = (genome_cache_key(&cg, 1, multispeed), (det_use * 100.0).round() as i32);
        if seen_gd.insert(k) {
            clean.push((ax, cg, det_use));
        }
    }
    clean
}

/// Lockstep GPU polishing for Top-K Cross-SID candidate seeds sharing the same fixed anchor.
/// Batches each coordinate phase (`Phase F`, `Phase V`, `Phase G`, `G follow-up`, final `polish_vol`)
/// across all active seeds into single `try_eval_cross_sid_mix_batches_cuda` calls while preserving
/// per-seed convergence and the `best_l * 1.35 + 0.05` relative pruning cap.
#[allow(clippy::too_many_arguments, clippy::type_complexity)]
fn polish_cross_sid_seeds_multi_anchor_lockstep(
    groups: &[(&[Vec<f32>], &[f32], &[f32], f32, &SidGenome, Option<(u8, u8, u8)>)],
    seeds_by_group: Vec<Vec<(f32, SidGenome, FilterSpec, f32, u8)>>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> Vec<(f32, SidGenome, FilterSpec, f32, u8)> {
    debug_assert_eq!(groups.len(), seeds_by_group.len());
    let run_sequential_group = |group_idx: usize,
                                seeds: Vec<(f32, SidGenome, FilterSpec, f32, u8)>,
                                init_best_l: f32| {
        let (fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum, primary_g1, subprog) =
            groups[group_idx];
        let mut best_l = init_best_l;
        let mut best_g = SidGenome::default();
        let mut best_f = FilterSpec::default();
        let mut best_det = 0.0f32;
        let mut best_vol = 15u8;
        let n_top = seeds.len().max(1);
        for (seed_i, (init_l, init_g, init_f, init_det, init_vol)) in seeds.into_iter().enumerate() {
            if let Some((st, p_lo, p_hi)) = subprog {
                let mid_p = p_lo + (p_hi.saturating_sub(p_lo)) / 2;
                let pct = mid_p + (((seed_i + 1) * (p_hi.saturating_sub(mid_p) as usize)) / n_top) as u8;
                report_subprogress(st, pct, 1, 1, best_l);
            }
            let cap_opt = if best_l.is_finite() { Some(best_l * 1.35 + 0.05) } else { None };
            let (pl, pg, pf, pdet, pvol) = polish_cross_sid_layer_capped(
                init_g,
                init_f,
                init_det,
                init_vol,
                init_l,
                fixed_sum_wavs,
                fixed_peaks,
                fixed_raw_peaks,
                fixed_gain_sum,
                Some(primary_g1),
                false,
                true,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
                cap_opt,
            );
            if pl < best_l {
                best_l = pl;
                best_g = pg;
                best_f = pf;
                best_det = pdet;
                best_vol = pvol;
            }
        }
        (best_l, best_g, best_f, best_det, best_vol)
    };

    let n_groups = groups.len();
    if n_groups == 0 {
        return Vec::new();
    }
    let total_seeds: usize = seeds_by_group.iter().map(|v| v.len()).sum();
    if total_seeds == 0 {
        return vec![(f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15); n_groups];
    }
    let coalesce_cuda = !samples.is_empty()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval());
    if total_seeds == 1 || !coalesce_cuda {
        return seeds_by_group
            .into_iter()
            .enumerate()
            .map(|(gi, seeds)| {
                if seeds.is_empty() {
                    (f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15)
                } else {
                    run_sequential_group(gi, seeds, f32::INFINITY)
                }
            })
            .collect();
    }

    let fixed_groups: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = groups
        .iter()
        .map(|&(fw, fp, frp, fg, _, _)| (fw, fp, frp, fg))
        .collect();

    struct SeedState {
        group_idx: usize,
        is_group_leader: bool,
        active: bool,
        pruned: bool,
        best_l: f32,
        best_g: SidGenome,
        best_f: FilterSpec,
        best_det: f32,
        best_vol: u8,
        last_vol_pol_key: Option<(SidGenome, FilterSpec, u32)>,
        round_start_l: f32,
    }

    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);

    let mut states: Vec<SeedState> = Vec::with_capacity(total_seeds);
    for (gi, seeds) in seeds_by_group.into_iter().enumerate() {
        for (seed_i, (l, mut g, f, det, vol)) in seeds.into_iter().enumerate() {
            strip_ringmod_sync_bits(&mut g);
            states.push(SeedState {
                group_idx: gi,
                is_group_leader: seed_i == 0,
                active: true,
                pruned: false,
                best_l: l,
                best_g: g,
                best_f: f,
                best_det: det,
                best_vol: vol.clamp(1, 15),
                last_vol_pol_key: None,
                round_start_l: l,
            });
        }
    }

    let fallback_remaining = |st_vec: &[SeedState]| -> Vec<(f32, SidGenome, FilterSpec, f32, u8)> {
        let mut out = Vec::with_capacity(n_groups);
        for gi in 0..n_groups {
            let mut best_l = f32::INFINITY;
            let mut best_g = SidGenome::default();
            let mut best_f = FilterSpec::default();
            let mut best_det = 0.0f32;
            let mut best_vol = 15u8;
            let mut remaining: Vec<(f32, SidGenome, FilterSpec, f32, u8)> = Vec::new();
            for s in st_vec.iter().filter(|s| s.group_idx == gi) {
                if s.pruned {
                    continue;
                }
                let needs_vol_pol = s.last_vol_pol_key != Some((s.best_g, s.best_f, s.best_det.to_bits()));
                if s.active || needs_vol_pol {
                    remaining.push((s.best_l, s.best_g, s.best_f, s.best_det, s.best_vol));
                } else if s.best_l < best_l {
                    best_l = s.best_l;
                    best_g = s.best_g;
                    best_f = s.best_f;
                    best_det = s.best_det;
                    best_vol = s.best_vol;
                }
            }
            if !remaining.is_empty() {
                remaining.sort_by(|a, b| a.0.total_cmp(&b.0));
                let (rl, rg, rf, rdet, rvol) = run_sequential_group(gi, remaining, best_l);
                if rl < best_l {
                    best_l = rl;
                    best_g = rg;
                    best_f = rf;
                    best_det = rdet;
                    best_vol = rvol;
                }
            }
            out.push((best_l, best_g, best_f, best_det, best_vol));
        }
        out
    };

    let prune_by_rel_cap = |st_vec: &mut [SeedState]| {
        let mut group_best = vec![f32::INFINITY; n_groups];
        for s in st_vec.iter() {
            if s.best_l < group_best[s.group_idx] {
                group_best[s.group_idx] = s.best_l;
            }
        }
        for s in st_vec.iter_mut() {
            // Keep each anchor's top-ranked seed unpruned, matching sequential `cap_opt = None` for seed 0.
            if s.is_group_leader {
                continue;
            }
            let gb = group_best[s.group_idx];
            if gb.is_finite() {
                let cap = gb * 1.35 + 0.05;
                if s.active && s.best_l > cap {
                    s.active = false;
                    s.pruned = true;
                }
            }
        }
    };

    let report_pct = |pct: u8, st_vec: &[SeedState]| {
        for (gi, g) in groups.iter().enumerate() {
            if let Some((st, p_lo, p_hi)) = g.5 {
                let cur_best = st_vec
                    .iter()
                    .filter(|s| s.group_idx == gi)
                    .map(|s| s.best_l)
                    .fold(f32::INFINITY, f32::min);
                let mapped = p_lo + (((p_hi.saturating_sub(p_lo) as usize) * (pct as usize)) / 100) as u8;
                report_subprogress(st, mapped, 1, 1, cur_best);
            }
        }
    };

    let push_vf_filter_jobs = |jobs: &mut Vec<crate::cuda_backend::GpuNoteJob>,
                               vf_cache: &[crate::sid_model::VoiceFrameSequence],
                               g: &SidGenome,
                               fs: &FilterSpec| {
        let f_opt = active_filter_opt(fs);
        for (s_idx, s) in samples.iter().enumerate() {
            jobs.push(build_gpu_note_job_with_filter(
                &vf_cache[s_idx],
                g,
                f_opt,
                renderer,
                true,
                s.midi_pitch,
            ));
        }
    };

    for round in 0..2 {
        if !states.iter().any(|s| s.active) {
            break;
        }
        for s in states.iter_mut() {
            if s.active {
                s.round_start_l = s.best_l;
            }
        }

        // Phase F: single batched GPU launch across all active seeds (cache VFs for Phase V reuse)
        let mut round_vf_cache: Vec<Option<Vec<crate::sid_model::VoiceFrameSequence>>> =
            (0..states.len()).map(|_| None).collect();
        let mut f_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
        let mut f_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
        let mut f_meta: Vec<(usize, Vec<(usize, FilterSpec)>, usize, usize)> = Vec::new();
        let mut f_group_base = 0usize;
        for (si, st) in states.iter().enumerate() {
            if !st.active {
                continue;
            }
            let active_mask = (1u8 << (st.best_g.role_ch & 0x07)) | st.best_f.filt_voice_mask | 0x07;
            let f_tagged = build_cross_sid_filter_cands(&st.best_f, active_mask);
            if f_tagged.is_empty() {
                continue;
            }
            let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        &st.best_g,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        st.best_det,
                    )
                })
                .collect();
            let res_start = f_mix_cands.len();
            for &(_, fs) in &f_tagged {
                push_vf_filter_jobs(&mut f_jobs, &vf_cache, &st.best_g, &fs);
                f_mix_cands.push((f_group_base, st.group_idx, st.best_vol, groups[st.group_idx].4));
                f_group_base += 1;
            }
            let res_end = f_mix_cands.len();
            f_meta.push((si, f_tagged, res_start, res_end));
            if round == 0 {
                round_vf_cache[si] = Some(vf_cache);
            }
        }

        let mut pending_combo_fs: Vec<Option<FilterSpec>> = vec![None; states.len()];
        let mut ran_phase_f: Vec<bool> = vec![false; states.len()];
        if !f_mix_cands.is_empty() {
            let _ts = CrossSidTraceScope::enter("eval_f_cands");
            let Some(f_losses) = try_eval_cross_sid_mix_batches_cuda(
                &f_jobs,
                &fixed_groups,
                &f_mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) else {
                return fallback_remaining(&states);
            };
            for (si, f_tagged, res_start, res_end) in f_meta {
                ran_phase_f[si] = true;
                let st = &mut states[si];
                let mut axis_f: [(f32, Option<FilterSpec>); 4] = [(st.best_l, None); 4];
                let mut f_best_l = st.best_l;
                let mut f_best = st.best_f;
                for (&(ax, fs), &fl) in f_tagged.iter().zip(f_losses[res_start..res_end].iter()) {
                    if fl < f_best_l {
                        f_best_l = fl;
                        f_best = fs;
                    }
                    if fl < axis_f[ax].0 {
                        axis_f[ax] = (fl, Some(fs));
                    }
                }
                if f_best.filt_enabled != 0 && st.best_f.filt_enabled != 0 {
                    let n_f_imp = (1..=3).filter(|&ax| axis_f[ax].1.is_some()).count();
                    if n_f_imp >= 2 {
                        let mut combo_f = st.best_f;
                        if let Some(fc) = axis_f[1].1 {
                            combo_f.filt_cutoff = fc.filt_cutoff;
                        }
                        if let Some(fr) = axis_f[2].1 {
                            combo_f.filt_res = fr.filt_res;
                        }
                        if let Some(fe) = axis_f[3].1 {
                            combo_f.filt_env_start = fe.filt_env_start;
                            combo_f.filt_env_ticks = fe.filt_env_ticks;
                            combo_f.filt_env_step = fe.filt_env_step;
                        }
                        if combo_f != f_best && combo_f != st.best_f {
                            pending_combo_fs[si] = Some(combo_f);
                        }
                    }
                }
                if f_best_l < st.best_l {
                    st.best_l = f_best_l;
                    st.best_f = f_best;
                }
            }
        }

        // Phase V (round 0 only): single batched GPU launch across all active seeds
        if round == 0 {
            let mut v_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
            let mut v_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
            let mut v_meta: Vec<(usize, Vec<u8>, Option<FilterSpec>, Vec<u8>, usize, usize, usize, FilterSpec)> = Vec::new();
            let mut v_group_base = 0usize;
            for (si, st) in states.iter().enumerate() {
                if !st.active {
                    continue;
                }
                let vf_owned;
                let vf_cache: &[crate::sid_model::VoiceFrameSequence] = match &round_vf_cache[si] {
                    Some(c) => c.as_slice(),
                    None => {
                        vf_owned = samples
                            .iter()
                            .map(|s| {
                                renderer.build_voice_frames_ex(
                                    &st.best_g,
                                    s.midi_pitch,
                                    s.gate_sec as f64,
                                    s.velocity_dyn as f64,
                                    1,
                                    true,
                                    None,
                                    exact_sec,
                                    st.best_det,
                                )
                            })
                            .collect::<Vec<_>>();
                        vf_owned.as_slice()
                    }
                };
                let g_base = v_group_base;
                push_vf_filter_jobs(&mut v_jobs, vf_cache, &st.best_g, &st.best_f);
                v_group_base += 1;
                let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != st.best_vol).collect();
                let v_start = v_mix_cands.len();
                for &v in &v_cands {
                    v_mix_cands.push((g_base, st.group_idx, v, groups[st.group_idx].4));
                }
                let v_mid = v_mix_cands.len();
                let mut combo_vols: Vec<u8> = Vec::new();
                let combo_f_opt = if ran_phase_f[si] { pending_combo_fs[si] } else { None };
                if let Some(cf) = combo_f_opt {
                    let g_cf = v_group_base;
                    push_vf_filter_jobs(&mut v_jobs, vf_cache, &st.best_g, &cf);
                    v_group_base += 1;
                    combo_vols.push(st.best_vol);
                    let vm3 = ((st.best_vol as i32) - 3).clamp(1, 15) as u8;
                    let vp3 = ((st.best_vol as i32) + 3).clamp(1, 15) as u8;
                    if vm3 != st.best_vol {
                        combo_vols.push(vm3);
                    }
                    if vp3 != st.best_vol && vp3 != vm3 {
                        combo_vols.push(vp3);
                    }
                    for &cv in &combo_vols {
                        v_mix_cands.push((g_cf, st.group_idx, cv, groups[st.group_idx].4));
                    }
                }
                let v_end = v_mix_cands.len();
                v_meta.push((si, v_cands, combo_f_opt, combo_vols, v_start, v_mid, v_end, st.best_f));
            }
            if !v_mix_cands.is_empty() {
                let _ts = CrossSidTraceScope::enter("polish_phase_v");
                let Some(v_losses) = try_eval_cross_sid_mix_batches_cuda(
                    &v_jobs,
                    &fixed_groups,
                    &v_mix_cands,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                ) else {
                    return fallback_remaining(&states);
                };
                for (si, v_cands, combo_f_opt, combo_vols, v_start, v_mid, v_end, pre_v_f) in v_meta {
                    let st = &mut states[si];
                    for (&v, &vl) in v_cands.iter().zip(v_losses[v_start..v_mid].iter()) {
                        if vl < st.best_l {
                            st.best_l = vl;
                            st.best_vol = v;
                        }
                    }
                    if let Some(cf) = combo_f_opt {
                        for (&cv, &cl) in combo_vols.iter().zip(v_losses[v_mid..v_end].iter()) {
                            if cl < st.best_l {
                                st.best_l = cl;
                                st.best_f = cf;
                                st.best_vol = cv;
                            }
                        }
                    }
                    if st.best_f == pre_v_f {
                        st.last_vol_pol_key = Some((st.best_g, st.best_f, st.best_det.to_bits()));
                    }
                }
            }
            prune_by_rel_cap(&mut states);
            report_pct(68, &states);
        }

        // Phase G: single batched GPU launch across all active seeds
        let mut g_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
        let mut g_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
        let mut g_meta: Vec<(usize, Vec<(usize, SidGenome, f32)>, usize, usize)> = Vec::new();
        let mut g_group_base = 0usize;
        for (si, st) in states.iter().enumerate() {
            if !st.active {
                continue;
            }
            let raw_g = build_cross_sid_genome_cands(&st.best_g, st.best_det, ms, false, true, true);
            let clean = dedup_cross_sid_gd_cands(raw_g, false, true, multispeed);
            if clean.is_empty() {
                continue;
            }
            let f_opt = active_filter_opt(&st.best_f);
            let res_start = g_mix_cands.len();
            for &(_, ref cg, det) in &clean {
                for s in samples {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        det,
                    );
                    g_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                }
                g_mix_cands.push((g_group_base, st.group_idx, st.best_vol, groups[st.group_idx].4));
                g_group_base += 1;
            }
            let res_end = g_mix_cands.len();
            g_meta.push((si, clean, res_start, res_end));
        }

        let mut g_bests: Vec<(f32, SidGenome, f32)> = states
            .iter()
            .map(|s| (s.best_l, s.best_g, s.best_det))
            .collect();
        let mut follow_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
        let mut follow_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
        let mut follow_meta: Vec<(usize, Vec<(usize, SidGenome, f32)>, usize, usize)> = Vec::new();
        let mut follow_group_base = 0usize;

        if !g_mix_cands.is_empty() {
            let _ts = CrossSidTraceScope::enter("polish_phase_d");
            let Some(g_losses) = try_eval_cross_sid_mix_batches_cuda(
                &g_jobs,
                &fixed_groups,
                &g_mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) else {
                return fallback_remaining(&states);
            };
            for (si, clean, res_start, res_end) in g_meta {
                let st = &states[si];
                let mut axis_best: [(f32, Option<(SidGenome, f32)>); 7] = [(st.best_l, None); 7];
                let mut g_best_l = st.best_l;
                let mut g_best_g = st.best_g;
                let mut g_best_det = st.best_det;
                for ((ax, cg, det), &l) in clean.into_iter().zip(g_losses[res_start..res_end].iter()) {
                    if l < g_best_l {
                        g_best_l = l;
                        g_best_g = cg;
                        g_best_det = det;
                    }
                    if l < axis_best[ax].0 {
                        axis_best[ax] = (l, Some((cg, det)));
                    }
                }
                g_bests[si] = (g_best_l, g_best_g, g_best_det);
                let n_g_imp = axis_best.iter().filter(|x| x.1.is_some()).count();
                if n_g_imp >= 2 {
                    let raw_f = build_cross_sid_follow_cands(
                        &st.best_g,
                        st.best_det,
                        &g_best_g,
                        g_best_det,
                        &axis_best,
                        ms,
                    );
                    let clean_f = dedup_cross_sid_gd_cands(raw_f, false, true, multispeed);
                    if !clean_f.is_empty() {
                        let f_opt = active_filter_opt(&st.best_f);
                        let f_start = follow_mix_cands.len();
                        for &(_, ref cg, det) in &clean_f {
                            for s in samples {
                                let vf = renderer.build_voice_frames_ex(
                                    cg,
                                    s.midi_pitch,
                                    s.gate_sec as f64,
                                    s.velocity_dyn as f64,
                                    1,
                                    true,
                                    None,
                                    exact_sec,
                                    det,
                                );
                                follow_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                            }
                            follow_mix_cands.push((follow_group_base, st.group_idx, st.best_vol, groups[st.group_idx].4));
                            follow_group_base += 1;
                        }
                        let f_end = follow_mix_cands.len();
                        follow_meta.push((si, clean_f, f_start, f_end));
                    }
                }
            }
        }

        if !follow_mix_cands.is_empty() {
            let _ts = CrossSidTraceScope::enter("polish_phase_d");
            let Some(f_losses) = try_eval_cross_sid_mix_batches_cuda(
                &follow_jobs,
                &fixed_groups,
                &follow_mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) else {
                for (si, st) in states.iter_mut().enumerate() {
                    if !st.active {
                        continue;
                    }
                    let (gl, gg, gdet) = g_bests[si];
                    if gl < st.best_l {
                        st.best_l = gl;
                        st.best_g = gg;
                        st.best_det = gdet;
                    }
                }
                return fallback_remaining(&states);
            };
            for (si, clean_f, f_start, f_end) in follow_meta {
                for ((_, cg, det), &l) in clean_f.into_iter().zip(f_losses[f_start..f_end].iter()) {
                    if l < g_bests[si].0 {
                        g_bests[si] = (l, cg, det);
                    }
                }
            }
        }

        for (si, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            let (gl, gg, gdet) = g_bests[si];
            if gl < st.best_l {
                st.best_l = gl;
                st.best_g = gg;
                st.best_det = gdet;
            }
            if st.best_l >= st.round_start_l - 1e-5 {
                st.active = false;
            }
        }
        prune_by_rel_cap(&mut states);
        report_pct(if round == 0 { 80 } else { 94 }, &states);
    }

    // Final batched polish_vol for only those seeds whose (g, f, det) changed since last full vol sweep
    let mut fv_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
    let mut fv_mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
    let mut fv_meta: Vec<(usize, Vec<u8>, usize, usize)> = Vec::new();
    let mut fv_group_base = 0usize;
    for (si, st) in states.iter().enumerate() {
        if st.pruned {
            continue;
        }
        let cur_key = (st.best_g, st.best_f, st.best_det.to_bits());
        if st.last_vol_pol_key == Some(cur_key) {
            continue;
        }
        let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != st.best_vol).collect();
        if v_cands.is_empty() {
            continue;
        }
        let f_opt = active_filter_opt(&st.best_f);
        for s in samples {
            let vf = renderer.build_voice_frames_ex(
                &st.best_g,
                s.midi_pitch,
                s.gate_sec as f64,
                s.velocity_dyn as f64,
                1,
                true,
                None,
                exact_sec,
                st.best_det,
            );
            fv_jobs.push(build_gpu_note_job_with_filter(&vf, &st.best_g, f_opt, renderer, true, s.midi_pitch));
        }
        let v_start = fv_mix_cands.len();
        for &v in &v_cands {
            fv_mix_cands.push((fv_group_base, st.group_idx, v, groups[st.group_idx].4));
        }
        let v_end = fv_mix_cands.len();
        fv_group_base += 1;
        fv_meta.push((si, v_cands, v_start, v_end));
    }
    if !fv_mix_cands.is_empty() {
        let _ts = CrossSidTraceScope::enter("polish_vol");
        if let Some(fv_losses) = try_eval_cross_sid_mix_batches_cuda(
            &fv_jobs,
            &fixed_groups,
            &fv_mix_cands,
            samples,
            ref_feats,
            &dyns,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            false,
        ) {
            for (si, v_cands, v_start, v_end) in fv_meta {
                let st = &mut states[si];
                for (&v, &vl) in v_cands.iter().zip(fv_losses[v_start..v_end].iter()) {
                    if vl < st.best_l {
                        st.best_l = vl;
                        st.best_vol = v;
                    }
                }
            }
        } else {
            for (si, v_cands, _, _) in fv_meta {
                let st = &mut states[si];
                let (fw, fp, frp, fg, pg1, _) = groups[st.group_idx];
                let (layer_wavs, layer_peaks, layer_raw_peaks) = render_layer_wavs_with_peak(
                    &st.best_g,
                    &st.best_f,
                    st.best_det,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                let (vl, vv) = eval_rendered_layer_vols_ex(
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    &v_cands,
                    fw,
                    fp,
                    frp,
                    fg,
                    pg1,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer.sr,
                    false,
                    use_par,
                );
                if vl < st.best_l {
                    st.best_l = vl;
                    st.best_vol = vv;
                }
            }
        }
    }

    let mut out = vec![(f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15); n_groups];
    for mut st in states {
        let slot = &mut out[st.group_idx];
        if st.best_l < slot.0 {
            strip_ringmod_sync_bits(&mut st.best_g);
            *slot = (st.best_l, st.best_g, st.best_f, st.best_det, st.best_vol);
        }
    }
    for (gi, g) in groups.iter().enumerate() {
        if let Some((st, _, p_hi)) = g.5 {
            report_subprogress(st, p_hi, 1, 1, out[gi].0);
        }
    }
    out
}

#[allow(clippy::too_many_arguments)]
fn polish_cross_sid_seeds_lockstep(
    top_seeds: Vec<(f32, SidGenome, FilterSpec, f32, u8)>,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    polish_cross_sid_seeds_multi_anchor_lockstep(
        &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum, primary_g1, subprog)],
        vec![top_seeds],
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    )
    .into_iter()
    .next()
    .unwrap_or((f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0, 15))
}

pub(super) fn polish_cross_sid_layer_capped(
    init_g: SidGenome,
    init_f: FilterSpec,
    init_detune: f32,
    init_vol: u8,
    init_l: f32,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1_if_fixed: Option<&SidGenome>,
    allow_ringmod_sync: bool,
    allow_detune: bool,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    abort_above: Option<f32>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let ms = multispeed.max(0);
    let mut best_g = init_g;
    if !allow_ringmod_sync {
        strip_ringmod_sync_bits(&mut best_g);
    }
    let mut best_f = init_f;
    let mut best_detune = if allow_detune { init_detune } else { 0.0 };
    let mut best_vol = init_vol.clamp(1, 15);
    let mut best_l = init_l;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let polish_vol = |cur_g: &SidGenome,
                      cur_f: &FilterSpec,
                      cur_detune: f32,
                      cur_vol: &mut u8,
                      cur_l: &mut f32| {
        if samples.is_empty() {
            return;
        }
        let primary_g1 = primary_g1_if_fixed.unwrap_or(cur_g);
        if crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
        {
            let f_opt = active_filter_opt(cur_f);
            let mut layer_jobs = Vec::with_capacity(samples.len());
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for s in samples {
                let vf = renderer.build_voice_frames_ex(
                    cur_g,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    cur_detune,
                );
                layer_jobs.push(build_gpu_note_job_with_filter(&vf, cur_g, f_opt, renderer, true, s.midi_pitch));
            }
            let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != *cur_vol).collect();
            if !v_cands.is_empty() {
                let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = v_cands
                    .iter()
                    .map(|&v| (0usize, 0usize, v, primary_g1))
                    .collect();
                let _ts = CrossSidTraceScope::enter("polish_vol");
                if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                    &layer_jobs,
                    &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                    &mix_cands,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    use_par,
                    false,
                ) {
                    for (&v, vl) in v_cands.iter().zip(losses.into_iter()) {
                        if vl < *cur_l {
                            *cur_l = vl;
                            *cur_vol = v;
                        }
                    }
                    return;
                }
            }
        }
        let (layer_wavs, layer_peaks, layer_raw_peaks) =
            render_layer_wavs_with_peak(cur_g, cur_f, cur_detune, samples, ref_feats, renderer, aa_decim);
        if use_par {
            let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != *cur_vol).collect();
            if !v_cands.is_empty() {
                let (vl, vv) = eval_rendered_layer_vols_ex(
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    &v_cands,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer.sr,
                    false,
                    use_par,
                );
                if vl < *cur_l {
                    *cur_l = vl;
                    *cur_vol = vv;
                }
            }
        } else {
            for step in [4i32, 2, 1] {
                let mut v_cands = Vec::with_capacity(4);
                for &k in &[2i32, 1, -1, -2] {
                    let v = ((*cur_vol as i32) + k * step).clamp(1, 15) as u8;
                    if v != *cur_vol && !v_cands.contains(&v) {
                        v_cands.push(v);
                    }
                }
                if v_cands.is_empty() {
                    continue;
                }
                let (vl, vv) = eval_rendered_layer_vols_ex(
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    &v_cands,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1,
                    samples,
                    ref_feats,
                    &dyns,
                    multispeed,
                    brightness,
                    renderer.sr,
                    false,
                    false,
                );
                if vl < *cur_l {
                    *cur_l = vl;
                    *cur_vol = vv;
                }
            }
        }
    };

    let eval_f_cands = |f_cands: Vec<FilterSpec>,
                        cur_g: &SidGenome,
                        cur_detune: f32,
                        cur_vol: u8,
                        cur_f: &mut FilterSpec,
                        cur_l: &mut f32| {
        // Deduplicate inactive filter specs (filt_enabled == 0 or filt_voice_mask == 0)
        let mut seen_inactive = false;
        let f_cands: Vec<FilterSpec> = f_cands
            .into_iter()
            .filter(|f| {
                if f.filt_enabled == 0 || (f.filt_voice_mask & 0x07) == 0 {
                    if seen_inactive {
                        return false;
                    }
                    seen_inactive = true;
                }
                true
            })
            .collect();
        if f_cands.is_empty() {
            return;
        }
        let losses = eval_filter_list_against_fixed(
            cur_g,
            cur_detune,
            cur_vol,
            &f_cands,
            fixed_sum_wavs,
            fixed_peaks,
            fixed_raw_peaks,
            fixed_gain_sum,
            primary_g1_if_fixed,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            opts.max_inner_threads,
        );
        for (fl, fspec) in losses.into_iter().zip(f_cands.into_iter()) {
            if fl < *cur_l {
                *cur_l = fl;
                *cur_f = fspec;
            }
        }
    };

    let eval_g_cands = |mut g_cands: Vec<SidGenome>,
                        cur_f: &FilterSpec,
                        cur_detune: f32,
                        cur_vol: u8,
                        cur_g: &mut SidGenome,
                        cur_l: &mut f32| {
        if g_cands.is_empty() {
            return;
        }
        if !allow_ringmod_sync {
            for cg in &mut g_cands {
                strip_ringmod_sync_bits(cg);
            }
        }
        let n_s = samples.len();
        let total_jobs = g_cands.len().saturating_mul(n_s);
        let f_opt = active_filter_opt(cur_f);
        let gpu_losses: Option<Vec<f32>> = if n_s > 0
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_jobs))
        {
            let mut flat_jobs = Vec::with_capacity(total_jobs);
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for cg in &g_cands {
                for s in samples {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        cur_detune,
                    );
                    flat_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                }
            }
            let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = g_cands
                .iter()
                .enumerate()
                .map(|(g_idx, cg)| (g_idx, 0usize, cur_vol, primary_g1_if_fixed.unwrap_or(cg)))
                .collect();
            let _ts = CrossSidTraceScope::enter("eval_g_cands");
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &flat_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) {
                Some(losses)
            } else {
                let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
                    flat_jobs.into_iter().enumerate().collect();
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim).map(|(wavs, eps, raw_pks)| {
                    let ms_val = ms_u8(multispeed);
                    let score_g = |g_idx: usize| -> f32 {
                        let base = g_idx * n_s;
                        let mut cand_feats = Vec::with_capacity(n_s);
                        for (i, s) in samples.iter().enumerate() {
                            let (mix, mix_peak) = mix_fixed_and_layer_vol_with_peak(
                                &fixed_sum_wavs[i],
                                fixed_gain_sum,
                                &wavs[base + i],
                                cur_vol,
                            );
                            let raw_peak = combine_mix_raw_peak(
                                mix_peak,
                                fixed_raw_peaks.get(i).copied().unwrap_or(0.0),
                                fixed_gain_sum,
                                raw_pks[base + i],
                                cur_vol,
                            );
                            let ep_max = fixed_peaks[i].max(eps[base + i]);
                            cand_feats.push(compute_audio_features_with_peak(
                                &mix,
                                renderer.sr,
                                s.midi_pitch,
                                Some(s.gate_sec as f64),
                                ep_max,
                                Some(raw_peak),
                                RESID_PATCH_FLAG_IS_REF,
                            ));
                        }
                        let primary_g1 = primary_g1_if_fixed.unwrap_or(&g_cands[g_idx]);
                        compute_patch_loss_ms(ref_feats, &cand_feats, primary_g1, &dyns, brightness, ms_val)
                    };
                    if use_par {
                        (0..g_cands.len()).into_par_iter().map(score_g).collect()
                    } else {
                        (0..g_cands.len()).map(score_g).collect()
                    }
                })
            }
        } else {
            None
        };

        let losses: Vec<f32> = if let Some(gl) = gpu_losses {
            gl
        } else {
            let run_one = |cg: &SidGenome| {
                eval_layer_against_fixed(
                    cg,
                    cur_f,
                    cur_detune,
                    cur_vol,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            if use_par {
                g_cands.par_iter().map(run_one).collect()
            } else {
                g_cands.iter().map(run_one).collect()
            }
        };
        for (gl, gcand) in losses.into_iter().zip(g_cands.into_iter()) {
            if gl < *cur_l {
                *cur_l = gl;
                *cur_g = gcand;
            }
        }
    };

    let coalesce_cuda = !samples.is_empty()
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval());

    if coalesce_cuda {
        let n_s = samples.len();
        let active_mask = (1u8 << (best_g.role_ch & 0x07)) | best_f.filt_voice_mask | 0x07;

        let eval_gd_batch = |cands_in: Vec<(usize, SidGenome, f32)>,
                             cur_f: &FilterSpec,
                             cur_vol: u8|
         -> Option<Vec<(usize, SidGenome, f32, f32)>> {
            if cands_in.is_empty() {
                return Some(Vec::new());
            }
            let f_opt = active_filter_opt(cur_f);
            let clean = dedup_cross_sid_gd_cands(cands_in, allow_ringmod_sync, allow_detune, multispeed);
            if clean.is_empty() {
                return Some(Vec::new());
            }
            let mut flat_jobs = Vec::with_capacity(clean.len() * n_s);
            let mut mix_cands = Vec::with_capacity(clean.len());
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            for (c_idx, &(_, ref cg, det)) in clean.iter().enumerate() {
                for s in samples {
                    let vf = renderer.build_voice_frames_ex(
                        cg,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        det,
                    );
                    flat_jobs.push(build_gpu_note_job_with_filter(&vf, cg, f_opt, renderer, true, s.midi_pitch));
                }
                mix_cands.push((c_idx, 0usize, cur_vol, primary_g1_if_fixed.unwrap_or(cg)));
            }
            let _ts = CrossSidTraceScope::enter("polish_phase_d");
            let losses = try_eval_cross_sid_mix_batches_cuda(
                &flat_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            )?;
            Some(
                clean
                    .into_iter()
                    .zip(losses.into_iter())
                    .map(|((ax, cg, det), l)| (ax, cg, det, l))
                    .collect(),
            )
        };

        let mut fast_gpu_ok = true;
        let mut last_vol_pol_key: Option<(SidGenome, FilterSpec, u32)> = None;
        for round in 0..2 {
            let round_start_l = best_l;

            // Phase F: Coalesce filter_seeds + cutoff + res + env into 1 GPU batch
            let f_tagged = build_cross_sid_filter_cands(&best_f, active_mask);
            if !f_tagged.is_empty() {
                let f_cands: Vec<FilterSpec> = f_tagged.iter().map(|&(_, f)| f).collect();
                let f_losses = eval_filter_list_against_fixed(
                    &best_g,
                    best_detune,
                    best_vol,
                    &f_cands,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    opts.max_inner_threads,
                );
                let mut axis_f: [(f32, Option<FilterSpec>); 4] = [(best_l, None); 4];
                let mut f_best_l = best_l;
                let mut f_best = best_f;
                for (&(ax, fs), fl) in f_tagged.iter().zip(f_losses.into_iter()) {
                    if fl < f_best_l {
                        f_best_l = fl;
                        f_best = fs;
                    }
                    if fl < axis_f[ax].0 {
                        axis_f[ax] = (fl, Some(fs));
                    }
                }
                let mut pending_combo_f: Option<FilterSpec> = None;
                if f_best.filt_enabled != 0 && best_f.filt_enabled != 0 {
                    let n_f_imp = (1..=3).filter(|&ax| axis_f[ax].1.is_some()).count();
                    if n_f_imp >= 2 {
                        let mut combo_f = best_f;
                        if let Some(fc) = axis_f[1].1 {
                            combo_f.filt_cutoff = fc.filt_cutoff;
                        }
                        if let Some(fr) = axis_f[2].1 {
                            combo_f.filt_res = fr.filt_res;
                        }
                        if let Some(fe) = axis_f[3].1 {
                            combo_f.filt_env_start = fe.filt_env_start;
                            combo_f.filt_env_ticks = fe.filt_env_ticks;
                            combo_f.filt_env_step = fe.filt_env_step;
                        }
                        if combo_f != f_best && combo_f != best_f {
                            pending_combo_f = Some(combo_f);
                        }
                    }
                }
                if f_best_l < best_l {
                    best_l = f_best_l;
                    best_f = f_best;
                }
                if round == 0 {
                    // Combine optional `combo_f` check into the same GPU batch as `polish_vol`
                    // (eliminating the standalone 1-candidate `items=3` launch).
                    let primary_g1 = primary_g1_if_fixed.unwrap_or(&best_g);
                    let f_opt_best = active_filter_opt(&best_f);
                    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                    let mut batch_jobs = Vec::with_capacity(if pending_combo_f.is_some() { 2 * n_s } else { n_s });
                    let build_vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
                        .iter()
                        .map(|s| {
                            renderer.build_voice_frames_ex(
                                &best_g,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                best_detune,
                            )
                        })
                        .collect();
                    for s_idx in 0..n_s {
                        batch_jobs.push(build_gpu_note_job_with_filter(
                            &build_vf_cache[s_idx],
                            &best_g,
                            f_opt_best,
                            renderer,
                            true,
                            samples[s_idx].midi_pitch,
                        ));
                    }
                    let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != best_vol).collect();
                    let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = v_cands
                        .iter()
                        .map(|&v| (0usize, 0usize, v, primary_g1))
                        .collect();
                    let mut combo_vols: Vec<u8> = Vec::new();
                    if let Some(cf) = pending_combo_f {
                        let f_opt_cf = active_filter_opt(&cf);
                        for s_idx in 0..n_s {
                            batch_jobs.push(build_gpu_note_job_with_filter(
                                &build_vf_cache[s_idx],
                                &best_g,
                                f_opt_cf,
                                renderer,
                                true,
                                samples[s_idx].midi_pitch,
                            ));
                        }
                        combo_vols.push(best_vol);
                        let vm3 = ((best_vol as i32) - 3).clamp(1, 15) as u8;
                        let vp3 = ((best_vol as i32) + 3).clamp(1, 15) as u8;
                        if vm3 != best_vol {
                            combo_vols.push(vm3);
                        }
                        if vp3 != best_vol && vp3 != vm3 {
                            combo_vols.push(vp3);
                        }
                        for &cv in &combo_vols {
                            mix_cands.push((1usize, 0usize, cv, primary_g1));
                        }
                    }
                    if !mix_cands.is_empty() {
                        let pre_v_f = best_f;
                        let _ts = CrossSidTraceScope::enter("polish_phase_v");
                        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                            &batch_jobs,
                            &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                            &mix_cands,
                            samples,
                            ref_feats,
                            &dyns,
                            multispeed,
                            brightness,
                            renderer,
                            aa_decim,
                            use_par,
                            false,
                        ) {
                            let n_v = v_cands.len();
                            for (&v, &vl) in v_cands.iter().zip(losses[..n_v].iter()) {
                                if vl < best_l {
                                    best_l = vl;
                                    best_vol = v;
                                }
                            }
                            if let Some(cf) = pending_combo_f {
                                for (&cv, &cl) in combo_vols.iter().zip(losses[n_v..].iter()) {
                                    if cl < best_l {
                                        best_l = cl;
                                        best_f = cf;
                                        best_vol = cv;
                                    }
                                }
                            }
                            if best_f == pre_v_f {
                                last_vol_pol_key = Some((best_g, best_f, best_detune.to_bits()));
                            }
                        } else {
                            polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
                            last_vol_pol_key = Some((best_g, best_f, best_detune.to_bits()));
                        }
                    }
                    if let Some(cap) = abort_above {
                        if best_l > cap {
                            return (best_l, best_g, best_f, best_detune, best_vol);
                        }
                    }
                }
            } else if round == 0 {
                polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
                last_vol_pol_key = Some((best_g, best_f, best_detune.to_bits()));
                if let Some(cap) = abort_above {
                    if best_l > cap {
                        return (best_l, best_g, best_f, best_detune, best_vol);
                    }
                }
            }

            // Phase G: Coalesce AD/D/S + R + PW + LFO + Wave + Detune + Delay into 1 GPU batch
            let g_cands = build_cross_sid_genome_cands(&best_g, best_detune, ms, allow_ringmod_sync, allow_detune, primary_g1_if_fixed.is_some());

            let Some(g_results) = eval_gd_batch(g_cands, &best_f, best_vol) else {
                fast_gpu_ok = false;
                break;
            };
            let mut axis_best: [(f32, Option<(SidGenome, f32)>); 7] = [(best_l, None); 7];
            let mut g_best_l = best_l;
            let mut g_best_g = best_g;
            let mut g_best_det = best_detune;
            for (ax, cg, det, l) in g_results {
                if l < g_best_l {
                    g_best_l = l;
                    g_best_g = cg;
                    g_best_det = det;
                }
                if l < axis_best[ax].0 {
                    axis_best[ax] = (l, Some((cg, det)));
                }
            }

            // Greedy non-conflicting multi-axis merge across improved axes
            let n_g_imp = axis_best.iter().filter(|x| x.1.is_some()).count();
            if n_g_imp >= 2 {
                let follow_cands = build_cross_sid_follow_cands(&best_g, best_detune, &g_best_g, g_best_det, &axis_best, ms);
                if !follow_cands.is_empty() {
                    if let Some(f_res) = eval_gd_batch(follow_cands, &best_f, best_vol) {
                        for (_, cg, det, l) in f_res {
                            if l < g_best_l {
                                g_best_l = l;
                                g_best_g = cg;
                                g_best_det = det;
                            }
                        }
                    }
                }
            }
            if g_best_l < best_l {
                best_l = g_best_l;
                best_g = g_best_g;
                best_detune = g_best_det;
            }
            if best_l >= round_start_l - 1e-5 {
                break;
            }
        }
        if fast_gpu_ok {
            let cur_vol_key = (best_g, best_f, best_detune.to_bits());
            if last_vol_pol_key != Some(cur_vol_key) {
                polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
            }
            if !allow_ringmod_sync {
                strip_ringmod_sync_bits(&mut best_g);
            }
            return (best_l, best_g, best_f, best_detune, best_vol);
        }
    }

    // 1. Filter mode / enabled / cutoff / resonance / envelope
    let mut filter_seeds: Vec<FilterSpec> = Vec::new();
    let active_mask = (1u8 << (best_g.role_ch & 0x07)) | best_f.filt_voice_mask | 0x07;
    if best_f.filt_enabled != 0 {
        for &mode in &[0x90u8, 0xA0, 0xC0, 0xB0] {
            if mode != best_f.filt_mode {
                let mut f = best_f;
                f.filt_mode = mode;
                f.filt_voice_mask = active_mask;
                filter_seeds.push(f);
            }
        }
        let mut dry_f = best_f;
        dry_f.filt_enabled = 0;
        filter_seeds.push(dry_f);
    } else {
        for &mode in &[0x90u8, 0xA0, 0xC0] {
            for &cut in &[0x38u8, 0x60, 0x90] {
                filter_seeds.push(FilterSpec {
                    filt_enabled: 1,
                    filt_mode: mode,
                    filt_cutoff: cut,
                    filt_res: 2,
                    filt_voice_mask: active_mask,
                    ..FilterSpec::default()
                });
            }
        }
    }
    eval_f_cands(filter_seeds, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);

    let polish_filter_cutoff_res_env =
        |cur_g: &SidGenome,
         cur_detune: f32,
         cur_vol: u8,
         cur_f: &mut FilterSpec,
         cur_l: &mut f32,
         include_env: bool| {
            if cur_f.filt_enabled == 0 {
                return;
            }
            if coalesce_cuda {
                let mut cut_res_cands = Vec::with_capacity(28);
                for &dc in &[-32i32, -24, -16, -12, -8, -4, -2, 2, 4, 8, 12, 16, 24, 32] {
                    let mut f = *cur_f;
                    f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                    cut_res_cands.push(f);
                }
                let kt = cur_f.filt_res & 0xF0;
                for r in 0u8..=15u8 {
                    let cand_res = kt | (r & 0x0F);
                    if cand_res != cur_f.filt_res {
                        let mut f = *cur_f;
                        f.filt_res = cand_res;
                        cut_res_cands.push(f);
                    }
                }
                eval_f_cands(cut_res_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            } else {
                for step in [16i32, 8, 4, 2] {
                    let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                        .iter()
                        .map(|&k| {
                            let mut f = *cur_f;
                            f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x10, 0xF8) as u8;
                            f
                        })
                        .collect();
                    eval_f_cands(cut_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
                }
                let kt = cur_f.filt_res & 0xF0;
                let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                    .map(|r| {
                        let mut f = *cur_f;
                        f.filt_res = kt | (r & 0x0F);
                        f
                    })
                    .collect();
                eval_f_cands(res_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            }

            if include_env {
                let mut env_cands = Vec::new();
                if coalesce_cuda {
                    for &dc in &[-6i32, -3, -2, 2, 3, 6] {
                        let mut f = *cur_f;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                        env_cands.push(f);
                    }
                }
                if cur_f.filt_env_ticks > 0 {
                    for ds in [-24i32, -12, 12, 24] {
                        let mut f = *cur_f;
                        f.filt_env_start = ((f.filt_env_start as i32) + ds).clamp(0x10, 0xF8) as u8;
                        env_cands.push(f);
                    }
                    for &step in &[-14i8, -11, -8, -5, -3, 3, 6, 10] {
                        let mut f = *cur_f;
                        f.filt_env_step = step;
                        env_cands.push(f);
                    }
                    for &ticks in &[8u8, 14, 20, 28] {
                        let mut f = *cur_f;
                        f.filt_env_ticks = ticks;
                        env_cands.push(f);
                    }
                    let mut f_no_env = *cur_f;
                    f_no_env.filt_env_ticks = 0;
                    f_no_env.filt_env_start = 0;
                    f_no_env.filt_env_step = 0;
                    env_cands.push(f_no_env);
                } else if (cur_f.filt_mode & 0x10) != 0 {
                    for &start_c in &[0xA0u8, 0xD0] {
                        for &step in &[-6i8, -10] {
                            let mut f = *cur_f;
                            f.filt_env_start = start_c;
                            f.filt_env_ticks = 14;
                            f.filt_env_step = step;
                            env_cands.push(f);
                        }
                    }
                }
                eval_f_cands(env_cands, cur_g, cur_detune, cur_vol, cur_f, cur_l);
            }
        };

    polish_filter_cutoff_res_env(&best_g, best_detune, best_vol, &mut best_f, &mut best_l, true);
    polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);

    if let Some(cap) = abort_above {
        if best_l > cap {
            return (best_l, best_g, best_f, best_detune, best_vol);
        }
    }

    // 2. ADSR A / D / S / R
    let mut ad_cands = Vec::new();
    let base_a = ((best_g.ad >> 4) & 0x0F) as i32;
    let base_d = (best_g.ad & 0x0F) as i32;
    let base_s = ((best_g.sr >> 4) & 0x0F) as i32;
    let base_r = (best_g.sr & 0x0F) as i32;
    for da in -2i32..=2 {
        for dd in -2i32..=2 {
            if da == 0 && dd == 0 {
                continue;
            }
            let mut c = best_g;
            c.ad = (((base_a + da).clamp(0, 11) as u8) << 4) | ((base_d + dd).clamp(0, 15) as u8);
            enforce_nohr_noise_invariant(&mut c, ms);
            clamp_cmd_setsr_invariant(&mut c);
            ad_cands.push(c);
        }
    }
    for ds in -2i32..=2 {
        if ds == 0 {
            continue;
        }
        let mut c = best_g;
        c.sr = (((base_s + ds).clamp(0, 15) as u8) << 4) | (base_r as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        ad_cands.push(c);
    }
    eval_g_cands(ad_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

    let cur_s = best_g.sr & 0xF0;
    let cur_r = (best_g.sr & 0x0F) as i32;
    let mut r_cands = Vec::new();
    for dr in -2i32..=2 {
        if dr == 0 {
            continue;
        }
        let mut c = best_g;
        c.sr = cur_s | ((cur_r + dr).clamp(0, 15) as u8);
        enforce_nohr_noise_invariant(&mut c, ms);
        clamp_cmd_setsr_invariant(&mut c);
        r_cands.push(c);
    }
    eval_g_cands(r_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);

    // 3. Pulse width + LFO modulation
    if genome_uses_pulse(&best_g) {
        for step in [96i32, 32, 8] {
            let pw_cands: Vec<SidGenome> = [-2i32, -1, 1, 2]
                .iter()
                .map(|&k| {
                    let mut c = best_g;
                    c.pt_init = ((c.pt_init as i32) + k * step).clamp(0x0040, 0x0FC0) as u16;
                    sanitize_pulsetable(&mut c);
                    c
                })
                .collect();
            eval_g_cands(pw_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
        }
        let mut lfo_cands = Vec::new();
        for &spd in &[0u8, 2, 4, 8] {
            let mut c = best_g;
            c.pt_lfo_speed = spd;
            c.pt_lfo_ticks = if spd > 0 && c.pt_lfo_ticks == 0 {
                28
            } else {
                c.pt_lfo_ticks
            };
            sanitize_pulsetable(&mut c);
            lfo_cands.push(c);
        }
        eval_g_cands(lfo_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
    }

    // 4. Waveform / note-offset
    if best_g.wt_len == 1 {
        let mut wf_cands = Vec::new();
        let cur_w = best_g.wt_wave[0];
        let cur_n = best_g.wt_note[0];
        if (cur_w & 0x80) != 0 {
            for &n_off in &[0x00u8, 0x80 | 36, 0x80 | 48, 0x80 | 58, 0x80 | 68, 0x80 | 78] {
                if n_off != cur_n {
                    let mut c = best_g;
                    c.wt_note[0] = n_off;
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    wf_cands.push(c);
                }
            }
        } else if allow_ringmod_sync && (cur_w & 0x06) != 0 {
            for &cstep in &[-4i32, -3, -2, -1, 1, 2, 3, 4] {
                let mut c = best_g;
                c.ring_mod_ratio =
                    (c.ring_mod_ratio * 2.0f32.powf((cstep as f32) / 60.0)).clamp(0.35, 6.0);
                wf_cands.push(c);
            }
            for &n_off in &[0x00u8, 0x0C] {
                if n_off != cur_n {
                    let mut c = best_g;
                    c.wt_note[0] = n_off;
                    wf_cands.push(c);
                }
            }
        } else {
            for &w in &[0x11u8, 0x21, 0x41, 0x51, 0x61] {
                for &n_off in &[0x00u8, 0x0C, 0x13, 0x18] {
                    if w == cur_w && n_off == cur_n {
                        continue;
                    }
                    let mut c = best_g;
                    c.wt_wave[0] = w;
                    c.wt_note[0] = n_off;
                    sanitize_pulsetable(&mut c);
                    enforce_nohr_noise_invariant(&mut c, ms);
                    clamp_cmd_setsr_invariant(&mut c);
                    wf_cands.push(c);
                }
            }
        }
        eval_g_cands(wf_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
    }

    // 4b. Per-layer detune cents polish (±12 cents)
    if allow_detune {
        let detune_grid = [-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0];
        let detune_cands: Vec<f32> = detune_grid
            .iter()
            .copied()
            .filter(|&d| (d - best_detune).abs() > 1e-3)
            .collect();
        if !detune_cands.is_empty() {
            let run_one = |&d: &f32| {
                eval_layer_against_fixed(
                    &best_g,
                    &best_f,
                    d,
                    best_vol,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    primary_g1_if_fixed,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            let losses: Vec<f32> = if use_par {
                detune_cands.par_iter().map(run_one).collect()
            } else {
                detune_cands.iter().map(run_one).collect()
            };
            for (dl, d) in losses.into_iter().zip(detune_cands.into_iter()) {
                if dl < best_l {
                    best_l = dl;
                    best_detune = d;
                }
            }
        }
    }

    // 4c. Signal-driven Layer Start Delay (1..=3 fine flams + signal secondary attacks up to 49 frames)
    if primary_g1_if_fixed.is_some() {
        let prev_l = best_l;
        let signal_delays = detect_signal_delay_frames_from_features(ref_feats, multispeed);
        let delay_cands: Vec<SidGenome> = signal_delays
            .into_iter()
            .map(|d| with_silent_delay(&best_g, d))
            .collect();
        eval_g_cands(delay_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
        if best_l < prev_l {
            // Re-polish ADSR & vol against delayed onset
            let base_a = (best_g.ad >> 4) & 0x0F;
            let base_d = best_g.ad & 0x0F;
            let mut d_cands = Vec::with_capacity(6);
            for dd in [-2i32, -1, 1, 2] {
                let mut cg = best_g;
                cg.ad = (base_a << 4) | (((base_d as i32) + dd).clamp(0, 15) as u8);
                enforce_nohr_noise_invariant(&mut cg, ms);
                clamp_cmd_setsr_invariant(&mut cg);
                d_cands.push(cg);
            }
            eval_g_cands(d_cands, &best_f, best_detune, best_vol, &mut best_g, &mut best_l);
            let (d_wavs, d_peaks, d_raw_peaks) =
                render_layer_wavs_with_peak(&best_g, &best_f, best_detune, samples, ref_feats, renderer, aa_decim);
            let (vl, vv) = eval_rendered_layer_vols(
                &d_wavs,
                &d_peaks,
                &d_raw_peaks,
                &[4u8, 6, 8, 10, 12, 14, 15],
                fixed_sum_wavs,
                fixed_peaks,
                fixed_raw_peaks,
                fixed_gain_sum,
                primary_g1_if_fixed.unwrap(),
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer.sr,
                false,
            );
            if vl < best_l {
                best_l = vl;
                best_vol = vv;
            }
        }
    }

    // 4d. 4-bit $D418 volume polish across 1..=15 (reusing single y_layer render!)
    polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);

    // 5. Re-align filter cutoff & resonance after ADSR/PW/Wave/Detune/Vol polish
    if best_f.filt_enabled != 0 {
        if coalesce_cuda {
            let mut post_f_cands = Vec::with_capacity(26);
            for &dc in &[-16i32, -12, -8, -4, -2, 2, 4, 8, 12, 16] {
                let mut f = best_f;
                f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF8) as u8;
                post_f_cands.push(f);
            }
            let kt = best_f.filt_res & 0xF0;
            for r in 0u8..=15u8 {
                let cand_res = kt | (r & 0x0F);
                if cand_res != best_f.filt_res {
                    let mut f = best_f;
                    f.filt_res = cand_res;
                    post_f_cands.push(f);
                }
            }
            eval_f_cands(post_f_cands, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);
        } else {
            for step in [8i32, 4, 2] {
                let cut_cands: Vec<FilterSpec> = [-2i32, -1, 1, 2]
                    .iter()
                    .map(|&k| {
                        let mut f = best_f;
                        f.filt_cutoff = ((f.filt_cutoff as i32) + k * step).clamp(0x10, 0xF8) as u8;
                        f
                    })
                    .collect();
                eval_f_cands(cut_cands, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);
            }
            let kt = best_f.filt_res & 0xF0;
            let res_cands: Vec<FilterSpec> = (0u8..=15u8)
                .map(|r| {
                    let mut f = best_f;
                    f.filt_res = kt | (r & 0x0F);
                    f
                })
                .collect();
            eval_f_cands(res_cands, &best_g, best_detune, best_vol, &mut best_f, &mut best_l);
        }
        polish_vol(&best_g, &best_f, best_detune, &mut best_vol, &mut best_l);
    }

    if !allow_ringmod_sync {
        strip_ringmod_sync_bits(&mut best_g);
    }

    (best_l, best_g, best_f, best_detune, best_vol)
}

/// Returns `true` when a filter is inactive (`filt_enabled == 0` or zero voice mask) or has
/// low true resonance `(filt_res & 0x0F) <= 8` (upper nibble `0xF0` holds keytracking).
#[inline]
fn is_low_res_or_inactive_filter(f: &FilterSpec) -> bool {
    f.filt_enabled == 0 || (f.filt_voice_mask & 0x07) == 0 || (f.filt_res & 0x0F) <= 8
}

/// Returns the index of the lowest-loss candidate whose filter is inactive or satisfies
/// `(filt_res & 0x0F) <= 8` (preserving the upper keytracking nibble `0xF0`).
fn select_low_res_filter_candidate_idx(cands: &[(f32, FilterSpec)]) -> Option<usize> {
    cands
        .iter()
        .enumerate()
        .filter(|(_, (loss, f))| loss.is_finite() && is_low_res_or_inactive_filter(f))
        .min_by(|(_, a), (_, b)| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal))
        .map(|(idx, _)| idx)
}

/// Selects diverse polishing seeds from `primary` (exact Tier-F2 verified candidates),
/// optionally falling back to `secondary` (unverified screening candidates) only when `primary`
/// contains no low-resonance/inactive candidate.
/// Preserves:
/// 1. best overall seed at index 0,
/// 2. distinct complementary roles,
/// 3. at least one detuned seed (`|detune_cents| > 0.5`) when `limit >= 2`,
/// 4. at least one low-resonance/inactive filter seed when `limit >= 3` without evicting the sole detuned seed.
/// Returns `(seeds, used_secondary_ranked_idx)`.
fn select_diverse_cross_sid_seeds(
    library: &[CrossSidCandGroup],
    primary: &[(f32, usize, FilterSpec, u8, usize)],
    secondary: &[(f32, usize, FilterSpec, u8, usize)],
    limit: usize,
) -> (Vec<(f32, SidGenome, FilterSpec, f32, u8)>, Option<usize>) {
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
        } else if let Some(si) = pick_lr(secondary) {
            Some((secondary[si], Some(si)))
        } else {
            None
        };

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

#[allow(clippy::too_many_arguments)]
pub(super) fn finalize_ranked_and_polish_cross_sid_layer(
    library: &[CrossSidCandGroup],
    mut ranked: Vec<(f32, usize, FilterSpec, u8, usize)>,
    pre_built_task_jobs: Option<&[crate::cuda_backend::GpuNoteJob]>,
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    aa_decim: bool,
    use_par: bool,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    let n_s = samples.len();
    ranked.sort_by(|a, b| a.0.total_cmp(&b.0));

    // Re-score Top-16 screened seeds with full Tier-F2 precision before selecting seeds to polish.
    let n_recheck = ranked.len().min(16);
    if n_recheck > 0 && n_s > 0 {
        let f2_losses_cuda: Option<Vec<f32>> = if crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, n_recheck.saturating_mul(n_s)))
        {
            let mut recheck_jobs = Vec::with_capacity(n_recheck * n_s);
            let mut recheck_mix = Vec::with_capacity(n_recheck);
            for (r_i, &(_, g_idx, fspec, v, t_idx)) in ranked[..n_recheck].iter().enumerate() {
                if let Some(all_jobs) = pre_built_task_jobs {
                    let base = t_idx * n_s;
                    recheck_jobs.extend_from_slice(&all_jobs[base..base + n_s]);
                } else {
                    let grp = &library[g_idx];
                    let f_opt = active_filter_opt(&fspec);
                    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                    for s in samples {
                        let vf = renderer.build_voice_frames_ex(
                            &grp.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            grp.detune_cents,
                        );
                        recheck_jobs.push(build_gpu_note_job_with_filter(
                            &vf,
                            &grp.genome,
                            f_opt,
                            renderer,
                            true,
                            s.midi_pitch,
                        ));
                    }
                }
                recheck_mix.push((r_i, 0usize, v, primary_g1));
            }
            let _ts = CrossSidTraceScope::enter("finalize_recheck");
            try_eval_cross_sid_mix_batches_cuda(
                &recheck_jobs,
                &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
                &recheck_mix,
                samples,
                ref_feats,
                dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            )
        } else {
            None
        };
        let f2_losses: Vec<f32> = if let Some(gl) = f2_losses_cuda {
            gl
        } else {
            let eval_f2 = |&(_, g_idx, fspec, v, _): &(f32, usize, FilterSpec, u8, usize)| -> f32 {
                let grp = &library[g_idx];
                eval_layer_against_fixed(
                    &grp.genome,
                    &fspec,
                    grp.detune_cents,
                    v,
                    fixed_sum_wavs,
                    fixed_peaks,
                    fixed_raw_peaks,
                    fixed_gain_sum,
                    Some(primary_g1),
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            if use_par {
                ranked[..n_recheck].par_iter().map(eval_f2).collect()
            } else {
                ranked[..n_recheck].iter().map(eval_f2).collect()
            }
        };
        for (i, fl) in f2_losses.into_iter().enumerate() {
            ranked[i].0 = fl;
        }
        ranked[..n_recheck].sort_by(|a, b| a.0.total_cmp(&b.0));
    }

    if let Some((st, p_lo, p_hi)) = subprog {
        let mid_p = p_lo + (p_hi.saturating_sub(p_lo)) / 2;
        report_subprogress(st, mid_p, 1, 1, ranked.first().map(|r| r.0).unwrap_or(f32::INFINITY));
    }

    // Diversity selection capped to Top-3: prefer F2-verified slice (`ranked[..n_recheck]`)
    // before falling back to unverified tail (`ranked[n_recheck..]`) for low-res preservation.
    let (primary_slice, secondary_slice) = ranked.split_at(n_recheck);
    let (mut top_seeds, used_sec_idx) =
        select_diverse_cross_sid_seeds(library, primary_slice, secondary_slice, 3);
    if let Some(sec_i) = used_sec_idx {
        // Re-score the fallback secondary low-res seed at exact Tier-F2 so all polish seeds share one loss scale.
        let (_, gi, fspec, v, _) = secondary_slice[sec_i];
        let grp = &library[gi];
        let f2_l = eval_layer_against_fixed(
            &grp.genome,
            &fspec,
            grp.detune_cents,
            v,
            fixed_sum_wavs,
            fixed_peaks,
            fixed_raw_peaks,
            fixed_gain_sum,
            Some(primary_g1),
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            false,
        );
        if let Some(slot) = top_seeds.iter_mut().find(|s| {
            s.1 == grp.genome
                && s.2 == fspec
                && s.4 == v
                && (s.3 - grp.detune_cents).abs() < 1e-4
        }) {
            slot.0 = f2_l;
        }
    }

    polish_cross_sid_seeds_lockstep(
        top_seeds,
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
        primary_g1,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
        subprog,
    )
}

#[allow(clippy::too_many_arguments, clippy::type_complexity)]
pub(super) fn try_screen_cross_sid_anchors_stft(
    library: &[CrossSidCandGroup],
    anchors: &[(&[Vec<f32>], &[f32], &[f32], f32, &SidGenome, usize, Option<(u8, u8, u8)>)],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> Option<Vec<(f32, SidGenome, FilterSpec, f32, u8)>> {
    let cuda = crate::cuda_backend::global_cuda_engine()?;
    let n_s = samples.len();
    if n_s == 0
        || anchors.is_empty()
        || !cuda.has_stft_bank_gpu()
        || !cuda.has_gpu_loss_eval()
    {
        return None;
    }
    let ref_h = try_upload_ref_handle(ref_feats)?;

    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let ms_val = ms_u8(multispeed);

    let mut tasks: Vec<(usize, FilterSpec)> = Vec::new();
    let mut prefix_task_ends: Vec<usize> = Vec::with_capacity(library.len() + 1);
    prefix_task_ends.push(0);
    for (g_idx, grp) in library.iter().enumerate() {
        for &fspec in &grp.filters {
            tasks.push((g_idx, fspec));
        }
        prefix_task_ends.push(tasks.len());
    }
    if tasks.is_empty() || !cuda_should_batch_note_jobs(cuda, tasks.len().saturating_mul(n_s)) {
        return None;
    }
    for &(_, _, _, _, _, _, subprog) in anchors {
        if let Some((st, p_lo, _)) = subprog {
            report_subprogress(st, p_lo, 1, 1, f32::INFINITY);
        }
    }

    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let render_vf = |grp: &CrossSidCandGroup| -> Vec<crate::sid_model::VoiceFrameSequence> {
        samples
            .iter()
            .map(|s| {
                renderer.build_voice_frames_ex(
                    &grp.genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    grp.detune_cents,
                )
            })
            .collect()
    };
    let vf_caches: Vec<Vec<crate::sid_model::VoiceFrameSequence>> = if use_par {
        library.par_iter().map(render_vf).collect()
    } else {
        library.iter().map(render_vf).collect()
    };

    let (mut min_nf, mut max_nf) = (usize::MAX, 0usize);
    for v in &vf_caches {
        for vf in v {
            let nf = vf.n_frames.max(1);
            min_nf = min_nf.min(nf);
            max_nf = max_nf.max(nf);
        }
    }
    if max_nf == 0 || max_nf > 256 || max_nf.saturating_sub(min_nf) > 2 {
        return None;
    }
    let nf_common = max_nf;
    let n_out_common = nf_common.checked_mul(renderer.samples_per_frame)?;
    if n_out_common == 0 {
        return None;
    }
    for &(fw, fp, frp, _, _, _, _) in anchors {
        if fw.len() < n_s
            || fp.len() < n_s
            || frp.len() < n_s
            || fw[..n_s]
                .iter()
                .any(|w| w.is_empty() || w.len() + 2 * renderer.samples_per_frame < n_out_common)
        {
            return None;
        }
    }

    let total_note_jobs = tasks.len() * n_s;
    let all_lib_jobs: Vec<crate::cuda_backend::GpuNoteJob> = if use_par {
        (0..total_note_jobs)
            .into_par_iter()
            .map(|job_i| {
                let t_idx = job_i / n_s;
                let s_idx = job_i % n_s;
                let (g_idx, fspec) = tasks[t_idx];
                let g = &library[g_idx].genome;
                build_gpu_note_job_with_filter(
                    &vf_caches[g_idx][s_idx],
                    g,
                    active_filter_opt(&fspec),
                    renderer,
                    true,
                    samples[s_idx].midi_pitch,
                )
            })
            .collect()
    } else {
        let mut v = Vec::with_capacity(total_note_jobs);
        for &(g_idx, fspec) in &tasks {
            let g = &library[g_idx].genome;
            let f_opt = active_filter_opt(&fspec);
            for s_idx in 0..n_s {
                v.push(build_gpu_note_job_with_filter(
                    &vf_caches[g_idx][s_idx],
                    g,
                    f_opt,
                    renderer,
                    true,
                    samples[s_idx].midi_pitch,
                ));
            }
        }
        v
    };

    // 1. Render Cross-SID candidate library ONCE into VRAM STFT bank
    trace_gpu_dispatch(
        &GPU_STFT_DISPATCH_COUNT,
        "stft_anchor_screen",
        all_lib_jobs.len(),
        min_nf,
        max_nf,
    );
    let lib_bank = cuda
        .render_jobs_to_stft_bank(
            &all_lib_jobs,
            fused_batch_cfg(renderer, nf_common, n_out_common, aa_decim),
        )
        .ok()?;

    // 2. Upload ALL anchor fixed_sum_wavs ONCE into VRAM fixed STFT bank
    let mut fixed_refs: Vec<&[f32]> = Vec::with_capacity(anchors.len() * n_s);
    let mut fixed_eps: Vec<f32> = Vec::with_capacity(anchors.len() * n_s);
    let mut fixed_raw_pks: Vec<f32> = Vec::with_capacity(anchors.len() * n_s);
    for &(fw, fp, frp, _, _, _, _) in anchors {
        for s_idx in 0..n_s {
            let take = fw[s_idx].len().min(n_out_common);
            fixed_refs.push(&fw[s_idx][..take]);
            fixed_eps.push(fp[s_idx]);
            fixed_raw_pks.push(frp[s_idx]);
        }
    }
    let fixed_bank = cuda
        .render_fixed_wavs_to_stft_bank(&fixed_refs, &fixed_eps, &fixed_raw_pks, n_out_common, renderer.sr)
        .ok()?;

    // 3. Evaluate ALL (anchor x task x cand_vols) mixes in ONE GPU STFT-mix kernel launch
    let mut mixes: Vec<crate::cuda_backend::CrossSidMixSpec> = Vec::new();
    let mut mix_genomes: Vec<SidGenome> = Vec::new();
    let mut task_vol_slices: Vec<Vec<(usize, usize, usize)>> = Vec::with_capacity(anchors.len());
    for (a_idx, &(_, _, _, fixed_gain_sum, primary_g1, grp_limit, _)) in anchors.iter().enumerate() {
        let task_lim = prefix_task_ends[grp_limit.min(library.len())];
        let mut ranges = Vec::with_capacity(task_lim);
        for t_idx in 0..task_lim {
            let (g_idx, _) = tasks[t_idx];
            let vols = library[g_idx].cand_vols;
            let cand_start = mix_genomes.len();
            for &v in vols {
                mix_genomes.push(*primary_g1);
                for (s_idx, s) in samples.iter().enumerate() {
                    mixes.push(crate::cuda_backend::CrossSidMixSpec {
                        layer_job_idx: t_idx * n_s + s_idx,
                        fixed_idx: a_idx * n_s + s_idx,
                        fixed_gain_sum,
                        layer_vol: v,
                        midi_pitch: s.midi_pitch,
                        gate_sec: Some(s.gate_sec as f64),
                    });
                }
            }
            ranges.push((t_idx, cand_start, mix_genomes.len()));
        }
        task_vol_slices.push(ranges);
    }

    let stft_fast_f1 = gate_batch_fast_f1(true, &mix_genomes, ref_feats);
    let mix_losses = cuda
        .eval_stft_mix_losses_batch(
            &lib_bank,
            &fixed_bank,
            &mixes,
            &crate::cuda_backend::MelodicLossInputs {
                ref_handle: &ref_h,
                genomes: &mix_genomes,
                sample_dyns: &dyns,
                patch_flags: None,
                loss_cfg: crate::cuda_backend::LossEvalConfig {
                    brightness,
                    multispeed: ms_val,
                    include_fine_am: false,
                    fast_f1_loss: stft_fast_f1,
                },
            },
        )
        .ok()?;
    drop(fixed_bank);
    drop(lib_bank);
    if mix_losses.len() != mix_genomes.len() {
        return None;
    }

    // 4. Collect Top-6 distinct per anchor -> ONE combined exact Tier-F2 verification across ALL anchors ->
    // polish Primary Top-2 + at most the single best qualifying secondary anchor Top-1!
    let mut top6_per_anchor: Vec<Vec<(f32, usize, FilterSpec, u8, usize)>> =
        Vec::with_capacity(anchors.len());
    for (a_idx, _) in anchors.iter().enumerate() {
        let ranges = &task_vol_slices[a_idx];
        let mut ranked = Vec::with_capacity(ranges.len());
        for &(t_idx, lo, hi) in ranges {
            let (g_idx, fspec) = tasks[t_idx];
            let vols = library[g_idx].cand_vols;
            let mut best_loss = f32::INFINITY;
            let mut best_vol = vols.first().copied().unwrap_or(15).clamp(1, 15);
            for (off, &vl) in mix_losses[lo..hi].iter().enumerate() {
                if vl < best_loss {
                    best_loss = vl;
                    best_vol = vols[off].clamp(1, 15);
                }
            }
            ranked.push((best_loss, g_idx, fspec, best_vol, t_idx));
        }
        ranked.sort_by(|a, b| a.0.total_cmp(&b.0));
        let mut seen_cand: HashSet<(usize, Option<FilterCacheKey>)> = HashSet::with_capacity(8);
        let mut top6 = Vec::with_capacity(6);
        let mut best_low_res_skipped: Option<(f32, usize, FilterSpec, u8, usize)> = None;
        for item in ranked {
            if !seen_cand.insert((item.1, filter_cache_key(&item.2))) {
                continue;
            }
            if top6.len() < 6 {
                top6.push(item);
            } else if best_low_res_skipped.is_none()
                && !top6.iter().any(|r: &(f32, usize, FilterSpec, u8, usize)| is_low_res_or_inactive_filter(&r.2))
                && is_low_res_or_inactive_filter(&item.2)
            {
                best_low_res_skipped = Some(item);
                break;
            } else if top6.iter().any(|r: &(f32, usize, FilterSpec, u8, usize)| is_low_res_or_inactive_filter(&r.2)) {
                break;
            }
        }
        if let Some(lr_item) = best_low_res_skipped {
            if top6.len() == 6 {
                top6[5] = lr_item;
            } else {
                top6.push(lr_item);
            }
        }
        top6_per_anchor.push(top6);
    }

    // Combined exact Tier-F2 verification across all anchors' Top-6 in ONE GPU launch
    let mut fixed_groups: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = Vec::with_capacity(anchors.len());
    for &(fw, fp, frp, fg_sum, _, _, _) in anchors {
        fixed_groups.push((fw, fp, frp, fg_sum));
    }
    let mut uniq_t_map: HashMap<usize, usize> = HashMap::new();
    let mut verify_jobs: Vec<crate::cuda_backend::GpuNoteJob> = Vec::new();
    let mut verify_mix: Vec<(usize, usize, u8, &SidGenome)> = Vec::new();
    let mut verify_coords: Vec<(usize, usize)> = Vec::new();
    for (a_idx, top6) in top6_per_anchor.iter().enumerate() {
        let primary_g1 = anchors[a_idx].4;
        for (c_idx, &(_, _, _, v, t_idx)) in top6.iter().enumerate() {
            let lg_idx = *uniq_t_map.entry(t_idx).or_insert_with(|| {
                let id = verify_jobs.len() / n_s;
                let base = t_idx * n_s;
                verify_jobs.extend_from_slice(&all_lib_jobs[base..base + n_s]);
                id
            });
            verify_mix.push((lg_idx, a_idx, v, primary_g1));
            verify_coords.push((a_idx, c_idx));
        }
    }

    let _ts = CrossSidTraceScope::enter("anchor_verify_f2");
    if let Some(f2_losses) = try_eval_cross_sid_mix_batches_cuda(
        &verify_jobs,
        &fixed_groups,
        &verify_mix,
        samples,
        ref_feats,
        &dyns,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
        false,
    ) {
        for ((a_idx, c_idx), fl) in verify_coords.into_iter().zip(f2_losses.into_iter()) {
            top6_per_anchor[a_idx][c_idx].0 = fl;
        }
    } else {
        for (a_idx, &(fw, fp, frp, fixed_gain_sum, primary_g1, _, _)) in anchors.iter().enumerate() {
            let eval_f2 = |&(_, g_idx, fspec, v, _): &(f32, usize, FilterSpec, u8, usize)| -> f32 {
                let grp = &library[g_idx];
                eval_layer_against_fixed(
                    &grp.genome,
                    &fspec,
                    grp.detune_cents,
                    v,
                    fw,
                    fp,
                    frp,
                    fixed_gain_sum,
                    Some(primary_g1),
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    false,
                )
            };
            let fls: Vec<f32> = if use_par {
                top6_per_anchor[a_idx].par_iter().map(eval_f2).collect()
            } else {
                top6_per_anchor[a_idx].iter().map(eval_f2).collect()
            };
            for (c_idx, fl) in fls.into_iter().enumerate() {
                top6_per_anchor[a_idx][c_idx].0 = fl;
            }
        }
    }

    for top6 in &mut top6_per_anchor {
        top6.sort_by(|a, b| a.0.total_cmp(&b.0));
    }

    let primary_best_l = top6_per_anchor
        .first()
        .and_then(|v| v.first())
        .map(|r| r.0)
        .unwrap_or(f32::INFINITY);
    let mut best_sec_idx: Option<usize> = None;
    let mut best_sec_l = f32::INFINITY;
    for a_idx in 1..top6_per_anchor.len() {
        if let Some(first) = top6_per_anchor[a_idx].first() {
            if first.0 <= primary_best_l + 0.10 && first.0 < best_sec_l {
                best_sec_l = first.0;
                best_sec_idx = Some(a_idx);
            }
        }
    }

    let mut results = vec![
        (f32::INFINITY, SidGenome::default(), FilterSpec::default(), 0.0f32, 15u8);
        anchors.len()
    ];
    let mut polish_groups: Vec<(&[Vec<f32>], &[f32], &[f32], f32, &SidGenome, Option<(u8, u8, u8)>)> =
        Vec::new();
    let mut polish_seeds_by_group: Vec<Vec<(f32, SidGenome, FilterSpec, f32, u8)>> = Vec::new();
    let mut polish_anchor_indices: Vec<usize> = Vec::new();

    for (a_idx, &(fw, fp, frp, fixed_gain_sum, primary_g1, _, subprog)) in anchors.iter().enumerate() {
        let verified = &top6_per_anchor[a_idx];
        if let Some(&(l0, gi0, f0, v0, _)) = verified.first() {
            let grp0 = &library[gi0];
            let polish_limit = if a_idx == 0 {
                3usize
            } else if best_sec_idx == Some(a_idx) {
                1usize
            } else {
                0usize
            };
            if polish_limit == 0 {
                results[a_idx] = (l0, grp0.genome, f0, grp0.detune_cents, v0);
            } else {
                let (top_seeds, _) =
                    select_diverse_cross_sid_seeds(library, verified, &[], polish_limit);
                polish_groups.push((fw, fp, frp, fixed_gain_sum, primary_g1, subprog));
                polish_seeds_by_group.push(top_seeds);
                polish_anchor_indices.push(a_idx);
            }
        }
    }
    if !polish_groups.is_empty() {
        let polished = polish_cross_sid_seeds_multi_anchor_lockstep(
            &polish_groups,
            polish_seeds_by_group,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        for (a_idx, res) in polish_anchor_indices.into_iter().zip(polished.into_iter()) {
            results[a_idx] = res;
        }
    }
    Some(results)
}

pub(super) fn screen_and_polish_cross_sid_layer(
    library: &[CrossSidCandGroup],
    fixed_sum_wavs: &[Vec<f32>],
    fixed_peaks: &[f32],
    fixed_raw_peaks: &[f32],
    fixed_gain_sum: f32,
    primary_g1: &SidGenome,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    subprog: Option<(u8, u8, u8)>,
) -> (f32, SidGenome, FilterSpec, f32, u8) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    if let Some((st, p_lo, _)) = subprog {
        report_subprogress(st, p_lo, 1, 1, f32::INFINITY);
    }

    let mut tasks: Vec<(usize, FilterSpec)> = Vec::new();
    for (g_idx, grp) in library.iter().enumerate() {
        for &fspec in &grp.filters {
            tasks.push((g_idx, fspec));
        }
    }

    let n_s = samples.len();
    let total_note_jobs = tasks.len().saturating_mul(n_s);
    let cuda_ranked: Option<Vec<(f32, usize, FilterSpec, u8)>> = if n_s > 0
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|cuda| cuda_should_batch_note_jobs(cuda, total_note_jobs))
    {
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let render_vf = |grp: &CrossSidCandGroup| -> Vec<crate::sid_model::VoiceFrameSequence> {
            samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        &grp.genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        grp.detune_cents,
                    )
                })
                .collect()
        };
        let vf_caches: Vec<Vec<crate::sid_model::VoiceFrameSequence>> = if use_par {
            library.par_iter().map(render_vf).collect()
        } else {
            library.iter().map(render_vf).collect()
        };

        let flat_jobs: Vec<crate::cuda_backend::GpuNoteJob> = if use_par {
            (0..total_note_jobs)
                .into_par_iter()
                .map(|job_i| {
                    let t_idx = job_i / n_s;
                    let s_idx = job_i % n_s;
                    let (g_idx, fspec) = tasks[t_idx];
                    let g = &library[g_idx].genome;
                    let vf = &vf_caches[g_idx][s_idx];
                    build_gpu_note_job_with_filter(
                        vf,
                        g,
                        active_filter_opt(&fspec),
                        renderer,
                        true,
                        samples[s_idx].midi_pitch,
                    )
                })
                .collect()
        } else {
            let mut v = Vec::with_capacity(total_note_jobs);
            for &(g_idx, fspec) in &tasks {
                let g = &library[g_idx].genome;
                let f_opt = active_filter_opt(&fspec);
                for s_idx in 0..n_s {
                    v.push(build_gpu_note_job_with_filter(
                        &vf_caches[g_idx][s_idx],
                        g,
                        f_opt,
                        renderer,
                        true,
                        samples[s_idx].midi_pitch,
                    ));
                }
            }
            v
        };

        let total_vols: usize = tasks.iter().map(|&(gi, _)| library[gi].cand_vols.len()).sum();
        let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::with_capacity(total_vols);
        let mut task_ranges: Vec<(usize, usize)> = Vec::with_capacity(tasks.len());
        for (t_idx, &(g_idx, _)) in tasks.iter().enumerate() {
            let start = mix_cands.len();
            let vols = library[g_idx].cand_vols;
            for &v in vols {
                mix_cands.push((t_idx, 0usize, v, primary_g1));
            }
            task_ranges.push((start, mix_cands.len()));
        }

        let _ts = CrossSidTraceScope::enter("screen_mix");
        if let Some(mix_losses) = try_eval_cross_sid_mix_batches_cuda(
            &flat_jobs,
            &[(fixed_sum_wavs, fixed_peaks, fixed_raw_peaks, fixed_gain_sum)],
            &mix_cands,
            samples,
            ref_feats,
            &dyns,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
            true,
        ) {
            Some(
                tasks
                    .iter()
                    .enumerate()
                    .map(|(t_idx, &(g_idx, fspec))| {
                        let (lo, hi) = task_ranges[t_idx];
                        let vols = library[g_idx].cand_vols;
                        let mut best_loss = f32::INFINITY;
                        let mut best_vol = vols.first().copied().unwrap_or(15).clamp(1, 15);
                        for (off, &vl) in mix_losses[lo..hi].iter().enumerate() {
                            if vl < best_loss {
                                best_loss = vl;
                                best_vol = vols[off].clamp(1, 15);
                            }
                        }
                        (best_loss, g_idx, fspec, best_vol)
                    })
                    .collect(),
            )
        } else {
            let jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
                flat_jobs.into_iter().enumerate().collect();
            try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim).map(|(wavs, eps, raw_pks)| {
                let score_task = |t_idx: usize| -> (f32, usize, FilterSpec, u8) {
                    let (g_idx, fspec) = tasks[t_idx];
                    let base = t_idx * n_s;
                    let (loss, best_vol) = eval_rendered_layer_vols(
                        &wavs[base..base + n_s],
                        &eps[base..base + n_s],
                        &raw_pks[base..base + n_s],
                        library[g_idx].cand_vols,
                        fixed_sum_wavs,
                        fixed_peaks,
                        fixed_raw_peaks,
                        fixed_gain_sum,
                        primary_g1,
                        samples,
                        ref_feats,
                        &dyns,
                        multispeed,
                        brightness,
                        renderer.sr,
                        true,
                    );
                    (loss, g_idx, fspec, best_vol)
                };
                if use_par {
                    (0..tasks.len()).into_par_iter().map(score_task).collect()
                } else {
                    (0..tasks.len()).map(score_task).collect()
                }
            })
        }
    } else {
        None
    };

    let ranked: Vec<(f32, usize, FilterSpec, u8)> = if let Some(r) = cuda_ranked {
        r
    } else {
        // CPU fallback: pre-render dry prefilter PCM once per unique candidate group
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        let render_dry =
            |grp: &CrossSidCandGroup| -> Vec<(Vec<f32>, usize, bool, f32)> {
                samples
                    .iter()
                    .map(|s| {
                        renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                            &grp.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            grp.detune_cents,
                            aa_decim,
                            None,
                            exact_sec,
                        )
                    })
                    .collect()
            };
        let dry_caches: Vec<Vec<(Vec<f32>, usize, bool, f32)>> = if use_par {
            library.par_iter().map(render_dry).collect()
        } else {
            library.iter().map(render_dry).collect()
        };

        let eval_task = |&(g_idx, fspec): &(usize, FilterSpec)| -> (f32, usize, FilterSpec, u8) {
            let grp = &library[g_idx];
            let g = &grp.genome;
            let dcache = &dry_caches[g_idx];
            let f_opt = active_filter_opt(&fspec);
            let mut layer_wavs = Vec::with_capacity(samples.len());
            let mut layer_peaks = Vec::with_capacity(samples.len());
            let mut layer_raw_peaks = Vec::with_capacity(samples.len());
            for i in 0..samples.len() {
                let (ref dry, n_frames, has_t0, env_peak) = dcache[i];
                let (y, raw_peak) = renderer.apply_filter_to_dry_ex_with_peak(
                    dry,
                    n_frames,
                    has_t0,
                    f_opt,
                    g.role_ch,
                    true,
                    aa_decim,
                    samples[i].midi_pitch,
                    true,
                );
                layer_wavs.push(y);
                layer_peaks.push(env_peak);
                layer_raw_peaks.push(raw_peak);
            }
            let (loss, best_vol) = eval_rendered_layer_vols(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                grp.cand_vols,
                fixed_sum_wavs,
                fixed_peaks,
                fixed_raw_peaks,
                fixed_gain_sum,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer.sr,
                true,
            );
            (loss, g_idx, fspec, best_vol)
        };

        if use_par {
            tasks.par_iter().map(eval_task).collect()
        } else {
            tasks.iter().map(eval_task).collect()
        }
    };
    let ranked_with_tidx: Vec<(f32, usize, FilterSpec, u8, usize)> = ranked
        .into_iter()
        .enumerate()
        .map(|(t_idx, (l, g, f, v))| (l, g, f, v, t_idx))
        .collect();
    finalize_ranked_and_polish_cross_sid_layer(
        library,
        ranked_with_tidx,
        None,
        fixed_sum_wavs,
        fixed_peaks,
        fixed_raw_peaks,
        fixed_gain_sum,
        primary_g1,
        samples,
        ref_feats,
        &dyns,
        multispeed,
        brightness,
        renderer,
        opts,
        aa_decim,
        use_par,
        subprog,
    )
}

#[derive(Clone, Copy)]
pub(super) struct CrossSidLayerSpec {
    pub(super) genome: SidGenome,
    pub(super) filter: FilterSpec,
    pub(super) detune_cents: f32,
    pub(super) vol: u8,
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
    for b in 0..10 {
        let w = (mean_sust[b].max(0.0) as f64).powi(2);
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
    for b in 0..24 {
        let c = erb_center(b);
        if (500.0..=2200.0).contains(&c) && mean_sust[b] > mid_best_val {
            mid_best_val = mean_sust[b];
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
    let mut g = SidGenome::default();
    g.ad = ad;
    g.sr = sr;
    g.gatetimer = gatetimer;
    g.firstwave = 0xFF;
    g.role_ch = 0;
    g.pt_init = if pt_init != 0 { pt_init } else { 0x0580 };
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
pub(super) fn eval_joint_layers_slice(
    layer_wavs: &[Vec<Vec<f32>>],
    layer_peaks: &[Vec<f32>],
    layer_raw_peaks: &[Vec<f32>],
    layers: &[CrossSidLayerSpec],
    override_idx: Option<(usize, &[Vec<f32>], &[f32], &[f32])>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    sr: u32,
    multispeed: i32,
    brightness: f32,
) -> f32 {
    let k_len = layers.len();
    let total_gain: f32 = layers
        .iter()
        .map(|l| layer_vol_to_gain(l.vol))
        .sum::<f32>()
        .max(1e-6);
    let inv_gain = 1.0f32 / total_gain;
    let mut cand_feats = Vec::with_capacity(samples.len());
    for (s_idx, s) in samples.iter().enumerate() {
        let mut min_len = usize::MAX;
        let mut ep_max = 0.0f32;
        let mut max_layer_scaled_peak = 0.0f32;
        for k in 0..k_len {
            let (wk, pk, rk) = match override_idx {
                Some((ok, ow, op, orp)) if ok == k => (&ow[s_idx], op[s_idx], orp[s_idx]),
                _ => (&layer_wavs[k][s_idx], layer_peaks[k][s_idx], layer_raw_peaks[k][s_idx]),
            };
            min_len = min_len.min(wk.len());
            if pk > ep_max {
                ep_max = pk;
            }
            let g_k = layer_vol_to_gain(layers[k].vol) * inv_gain;
            if rk > 1.0 {
                max_layer_scaled_peak = max_layer_scaled_peak.max(rk * g_k);
            }
        }
        if min_len == usize::MAX {
            min_len = 0;
        }
        let mut mix = vec![0.0f32; min_len];
        for k in 0..k_len {
            let g_k = layer_vol_to_gain(layers[k].vol) * inv_gain;
            let wk: &[f32] = match override_idx {
                Some((ok, ow, _, _)) if ok == k => &ow[s_idx],
                _ => &layer_wavs[k][s_idx],
            };
            for i in 0..min_len {
                mix[i] += wk[i] * g_k;
            }
        }
        let mut peak = 0.0f32;
        for &v in &mix {
            let av = v.abs();
            if av > peak {
                peak = av;
            }
        }
        let raw_peak = peak.max(max_layer_scaled_peak);
        if peak > 1.0 {
            let inv_p = 1.0 / peak;
            for v in &mut mix {
                *v *= inv_p;
            }
        }
        cand_feats.push(compute_audio_features_with_peak(
            &mix,
            sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
            Some(raw_peak),
            RESID_PATCH_FLAG_IS_REF,
        ));
    }
    compute_patch_loss_ms(
        ref_feats,
        &cand_feats,
        &layers[0].genome,
        dyns,
        brightness,
        ms_u8(multispeed),
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_joint_layers_with_cache<const K: usize>(
    layer_wavs: &[Vec<Vec<f32>>; K],
    layer_peaks: &[Vec<f32>; K],
    layer_raw_peaks: &[Vec<f32>; K],
    layers: &[CrossSidLayerSpec; K],
    override_idx: Option<(usize, &[Vec<f32>], &[f32], &[f32])>,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    dyns: &[f32],
    sr: u32,
    multispeed: i32,
    brightness: f32,
) -> f32 {
    eval_joint_layers_slice(
        layer_wavs.as_slice(),
        layer_peaks.as_slice(),
        layer_raw_peaks.as_slice(),
        layers.as_slice(),
        override_idx,
        samples,
        ref_feats,
        dyns,
        sr,
        multispeed,
        brightness,
    )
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

    let mut pairs = Vec::with_capacity(chip0_cands.len() * chip1_cands.len());
    for i0 in 0..chip0_cands.len() {
        for i1 in 0..chip1_cands.len() {
            pairs.push((i0, i1));
        }
    }
    if crate::cuda_backend::global_cuda_engine()
        .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
    {
        let tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> = pairs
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
        for (&(i0, i1), l) in pairs.iter().zip(losses.into_iter()) {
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
        let tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> = triplets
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
        for (&(i0, i1, i2), l) in triplets.iter().zip(losses.into_iter()) {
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

#[inline]
fn sample_pitch_bounds(samples: &[NoteSample]) -> (i32, i32) {
    let mut min_p = i32::MAX;
    let mut max_p = i32::MIN;
    for s in samples {
        let p = s.midi_pitch;
        if p < min_p {
            min_p = p;
        }
        if p > max_p {
            max_p = p;
        }
    }
    if min_p <= max_p {
        (min_p, max_p)
    } else {
        (24, 96)
    }
}

#[inline]
fn max_wt_rel_semis(genome: &SidGenome) -> i32 {
    let n = (genome.wt_len as usize).min(16);
    let mut max_st = 0i32;
    for i in 0..n {
        let wb = genome.wt_wave[i];
        let nb = genome.wt_note[i];
        if wb < 0xF0 && nb < 0x80 {
            max_st = max_st.max(nb as i32);
        }
    }
    max_st
}

#[inline]
pub(crate) fn layer_pitch_in_gt2_range(
    min_pitch: i32,
    max_pitch: i32,
    detune_cents: f32,
    genome: &SidGenome,
) -> bool {
    let base_semis = (detune_cents / 100.0).round() as i32;
    let wt_max = max_wt_rel_semis(genome);
    (min_pitch + base_semis) >= 12 && (max_pitch + base_semis + wt_max) <= 107
}

pub(super) fn propose_joint_layer_mutation<const K: usize>(
    cur_layers: &[CrossSidLayerSpec; K],
    rng: &mut SmallRng,
    ms: i32,
    min_pitch: i32,
    max_pitch: i32,
    max_note_frames: i32,
) -> Option<(usize, CrossSidLayerSpec, bool, Vec<usize>)> {
    let k = rng.random_range(0..K);
    let orig = cur_layers[k];
    let mut cand = orig;
    let mut m_kind = rng.random_range(0..100);

    if (58..70).contains(&m_kind) && !genome_uses_pulse(&cand.genome) {
        m_kind = if rng.random_bool(0.6) { 25 } else { 90 };
    }
    if (70..82).contains(&m_kind) && k == 0 {
        m_kind = if rng.random_bool(0.5) { 88 } else { 25 };
    }

    if m_kind < 18 {
        let a = ((cand.genome.ad >> 4) & 0x0F) as i32;
        let d = (cand.genome.ad & 0x0F) as i32;
        let s = ((cand.genome.sr >> 4) & 0x0F) as i32;
        let r = (cand.genome.sr & 0x0F) as i32;
        match rng.random_range(0..5) {
            0 => {
                let da = rng.random_range(-3..=3);
                let na = (a + da).clamp(0, 15) as u8;
                cand.genome.ad = (na << 4) | (d as u8);
            }
            1 => {
                let dd = rng.random_range(-4..=4);
                let nd = (d + dd).clamp(0, 15) as u8;
                cand.genome.ad = ((a as u8) << 4) | nd;
            }
            2 => {
                let ds = rng.random_range(-4..=4);
                let ns = (s + ds).clamp(0, 15) as u8;
                cand.genome.sr = (ns << 4) | (r as u8);
            }
            3 => {
                let dr = rng.random_range(-3..=3);
                let nr = (r + dr).clamp(0, 15) as u8;
                cand.genome.sr = ((s as u8) << 4) | nr;
            }
            _ => {
                if k > 0 && rng.random_bool(0.4) {
                    let nd = rng.random_range(2..=7) as u8;
                    cand.genome.ad = nd;
                    cand.genome.sr = nd.min(6);
                } else {
                    let nd = rng.random_range(3..=10) as u8;
                    let ns = rng.random_range(6..=15) as u8;
                    cand.genome.ad = ((a.min(6) as u8) << 4) | nd;
                    cand.genome.sr = (ns << 4) | (r as u8);
                }
            }
        }
        enforce_nohr_noise_invariant(&mut cand.genome, ms);
        clamp_cmd_setsr_invariant(&mut cand.genome);
    } else if m_kind < 42 {
        cand.filter.filt_voice_mask = 0x07;
        if cand.filter.filt_enabled == 0 {
            cand.filter.filt_enabled = 1;
            let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
            cand.filter.filt_mode = modes[rng.random_range(0..modes.len())];
            cand.filter.filt_cutoff = rng.random_range(0x10..=0xB8);
            cand.filter.filt_res = rng.random_range(1..=12);
        } else {
            let f_act = rng.random_range(0..100);
            if f_act < 8 {
                cand.filter.filt_enabled = 0;
            } else if f_act < 24 {
                let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
                cand.filter.filt_mode = modes[rng.random_range(0..modes.len())];
            } else if f_act < 56 {
                let dc = rng.random_range(-24i32..=24);
                cand.filter.filt_cutoff =
                    ((cand.filter.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
            } else if f_act < 72 {
                let kt = cand.filter.filt_res & 0xF0;
                let new_res = rng.random_range(0..=15);
                cand.filter.filt_res = kt | (new_res & 0x0F);
            } else if cand.filter.filt_lfo_speed == 0 && rng.random_bool(0.15) {
                cand.filter.filt_lfo_ticks = rng.random_range(6..=16);
                cand.filter.filt_lfo_speed = rng.random_range(2..=6);
            } else if cand.filter.filt_stage2_delay == 0 && rng.random_bool(0.15) {
                let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
                cand.filter.filt_stage2_delay = rng.random_range(1u8..=3u8);
                cand.filter.filt_stage2_mode = modes[rng.random_range(0..modes.len())];
                cand.filter.filt_stage2_cutoff = rng.random_range(0x28u8..=0xC0u8);
                cand.filter.filt_stage2_res_mask = (rng.random_range(2u8..=10u8) << 4) | 0x07;
            } else if cand.filter.filt_env_ticks > 0 && rng.random_bool(0.20) {
                cand.filter.filt_env_ticks = 0;
                cand.filter.filt_env_start = 0;
                cand.filter.filt_env_step = 0;
            } else if rng.random_bool(0.35) {
                let starts = [0x18u8, 0x28, 0x38];
                let st_c = starts[rng.random_range(0..starts.len())];
                let ticks = rng.random_range(10..=24);
                let step = rng.random_range(3i8..=10);
                cand.filter.filt_env_start = st_c;
                cand.filter.filt_env_ticks = ticks;
                cand.filter.filt_env_step = step;
                cand.filter.filt_cutoff =
                    ((st_c as i32) + (ticks as i32) * (step as i32)).clamp(0x18, 0xE8) as u8;
            } else {
                let starts = [0x90u8, 0xB0, 0xC8, 0xD8, 0xE8];
                let st_c = starts[rng.random_range(0..starts.len())];
                let ticks = rng.random_range(6..=24);
                let step = rng.random_range(-13i8..=-3);
                cand.filter.filt_env_start = st_c;
                cand.filter.filt_env_ticks = ticks;
                cand.filter.filt_env_step = step;
                cand.filter.filt_cutoff =
                    ((st_c as i32) + (ticks as i32) * (step as i32)).clamp(0x04, 0xFF) as u8;
            }
        }
    } else if m_kind < 58 {
        if k == 0 {
            if cand.genome.wt_len == 1 {
                let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
                cand.genome.wt_wave[0] = waves[rng.random_range(0..waves.len())];
                cand.genome.wt_note[0] = 0x00;
            } else {
                let n = (cand.genome.wt_len as usize).min(16);
                let wave_rows: Vec<usize> = (0..n)
                    .filter(|&i| (0x10..0xF0).contains(&cand.genome.wt_wave[i]))
                    .collect();
                if !wave_rows.is_empty() {
                    let idx = wave_rows[rng.random_range(0..wave_rows.len())];
                    let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71];
                    cand.genome.wt_wave[idx] = waves[rng.random_range(0..waves.len())];
                }
            }
        } else {
            // Secondary Cross-SID layers allocate 1 voice on SID 2/3 (no dedicated Voice-3 modulator),
            // so keep secondary waveforms RingMod/Sync-free to match final export invariants.
            let waves = [0x11u8, 0x21, 0x31, 0x41, 0x51, 0x61, 0x71, 0x81];
            let w = waves[rng.random_range(0..waves.len())];
            let n_off = if w == 0x81 {
                let n_opts = [0x00u8, 0x80 | 48, 0x80 | 58, 0x80 | 68];
                n_opts[rng.random_range(0..n_opts.len())]
            } else {
                let base_semis = (cand.detune_cents / 100.0).round() as i32;
                let n_opts = [0x00u8, 0x0C, 0x13, 0x18, 0x1C];
                let mut valid = [0x00u8; 5];
                let mut n_v = 0usize;
                for &no in &n_opts {
                    if (max_pitch + base_semis + (no as i32)) <= 107 {
                        valid[n_v] = no;
                        n_v += 1;
                    }
                }
                if n_v > 0 { valid[rng.random_range(0..n_v)] } else { 0x00u8 }
            };
            if rng.random_bool(0.25) {
                // Multi-row WT with 0xF6 decay knee on Layer 2/3
                let s_low = rng.random_range(0u8..=6u8);
                let r_k = cand.genome.sr & 0x0F;
                set_wt_rows_with_loop(&mut cand.genome, &[(w, n_off), (2, 0x80), (0xF6, (s_low << 4) | r_k)], -1);
            } else {
                set_wt_rows_with_loop(&mut cand.genome, &[(w, n_off)], -1);
            }
            if w == 0x81 {
                clear_vibrato(&mut cand.genome);
            } else if cur_layers[0].genome.has_vib != 0
                && orig.genome.has_vib == cur_layers[0].genome.has_vib
            {
                sync_vibrato_from_primary(&mut cand.genome, &cur_layers[0].genome);
            }
        }
        sanitize_pulsetable(&mut cand.genome);
        enforce_nohr_noise_invariant(&mut cand.genome, ms);
        clamp_cmd_setsr_invariant(&mut cand.genome);
    } else if m_kind < 70 {
        if rng.random_bool(0.30) {
            cand.genome.pt_att_ticks = rng.random_range(0u8..=10u8);
            cand.genome.pt_att_delta = rng.random_range(-28i8..=28i8);
        } else {
            let dp = rng.random_range(-160i32..=160);
            cand.genome.pt_init = ((cand.genome.pt_init as i32) + dp).clamp(0x0080, 0x08C0) as u16;
        }
        if rng.random_bool(0.35) {
            let spds = [0u8, 2, 4, 6, 8, 12];
            let sp = spds[rng.random_range(0..spds.len())];
            cand.genome.pt_lfo_speed = sp;
            if sp > 0 && cand.genome.pt_lfo_ticks == 0 {
                cand.genome.pt_lfo_ticks = 28;
            }
        }
        sanitize_pulsetable(&mut cand.genome);
    } else if m_kind < 82 {
        let base_semi = (cand.detune_cents / 100.0).round() * 100.0;
        let micro = (cand.detune_cents - base_semi).clamp(-12.0, 12.0);
        if is_pitched_tonal_layer(&cand.genome) && rng.random_bool(0.35) {
            const BASE_SEMIS: [f32; 6] = [0.0, -1200.0, 1200.0, 1900.0, 2400.0, 2800.0];
            let wt_max = max_wt_rel_semis(&cand.genome);
            let mut choices: [f32; 6] = [0.0; 6];
            let mut n_ch = 0usize;
            for &b in &BASE_SEMIS {
                let b_st = (b / 100.0).round() as i32;
                if (b - base_semi).abs() > 1.0
                    && (min_pitch + b_st) >= 12
                    && (max_pitch + b_st + wt_max) <= 107
                {
                    choices[n_ch] = b;
                    n_ch += 1;
                }
            }
            if n_ch > 0 {
                let new_base = choices[rng.random_range(0..n_ch)];
                cand.detune_cents = new_base + micro;
            }
        } else if rng.random_bool(0.5) {
            let grid = [-12.0f32, -8.0, -5.0, -3.0, 0.0, 3.0, 5.0, 8.0, 12.0];
            cand.detune_cents = base_semi + grid[rng.random_range(0..grid.len())];
        } else {
            let dd = rng.random_range(-4.0f32..=4.0);
            cand.detune_cents = base_semi + (micro + dd).clamp(-12.0, 12.0);
        }
    } else if m_kind >= 94
        && k > 0
        && cur_layers[0].genome.has_vib != 0
        && is_pitched_tonal_layer(&cand.genome)
    {
        let primary = &cur_layers[0].genome;
        let is_synced = cand.genome.has_vib == primary.has_vib
            && cand.genome.vibdelay == primary.vibdelay
            && cand.genome.vib_cmp == primary.vib_cmp
            && cand.genome.vib_shift == primary.vib_shift;
        let target_state = if cand.genome.has_vib == 0 {
            if rng.random_bool(0.5) { 0u8 } else { 1u8 }
        } else if is_synced {
            if rng.random_bool(0.5) { 1u8 } else { 2u8 }
        } else {
            rng.random_range(0u8..3u8)
        };
        match target_state {
            0 => sync_vibrato_from_primary(&mut cand.genome, primary),
            1 => {
                sync_vibrato_from_primary(&mut cand.genome, primary);
                let ms_scale = ms.max(1);
                let max_vd = max_note_frames.clamp(1, 220);
                let offsets = [2i32, 4, 6];
                let offset = offsets[rng.random_range(0..offsets.len())] * ms_scale;
                let next_vd = ((primary.vibdelay as i32) + offset).clamp(1, max_vd);
                cand.genome.vibdelay = next_vd as u8;
                if rng.random_bool(0.5) {
                    let (vc, vs) = super::eval::perturb_physical_vibrato(rng, cand.genome.vib_cmp, cand.genome.vib_shift, ms);
                    cand.genome.vib_cmp = vc;
                    cand.genome.vib_shift = vs;
                }
            }
            _ => clear_vibrato(&mut cand.genome),
        }
    } else if m_kind >= 94 && k == 0 && orig.genome.has_vib != 0 {
        let ms_scale = ms.max(1);
        if rng.random_bool(0.35) {
            let max_vd = (60 * ms_scale).min(max_note_frames).clamp(1, 220);
            let dd = rng.random_range(-6i32..=6) * ms_scale;
            cand.genome.vibdelay = ((cand.genome.vibdelay as i32) + dd).clamp(1, max_vd) as u8;
        } else {
            let (vc, vs) = super::eval::perturb_physical_vibrato(rng, cand.genome.vib_cmp, cand.genome.vib_shift, ms);
            cand.genome.vib_cmp = vc;
            cand.genome.vib_shift = vs;
        }
    } else {
        let dv = rng.random_range(-4i32..=4);
        cand.vol = ((cand.vol as i32) + dv).clamp(1, 15) as u8;
    }

    if k > 0 {
        strip_ringmod_sync_bits(&mut cand.genome);
    }

    let synth_changed = cand.genome != orig.genome
        || cand.filter != orig.filter
        || (cand.detune_cents - orig.detune_cents).abs() > 1e-4;
    if !synth_changed && cand.vol == orig.vol {
        return None;
    }

    let k0_vib_changed = k == 0
        && (cand.genome.has_vib != orig.genome.has_vib
            || cand.genome.vibdelay != orig.genome.vibdelay
            || cand.genome.vib_cmp != orig.genome.vib_cmp
            || cand.genome.vib_shift != orig.genome.vib_shift);
    let synced_followers: Vec<usize> = if k0_vib_changed && orig.genome.has_vib != 0 {
        (1..K)
            .filter(|&j| {
                is_pitched_tonal_layer(&cur_layers[j].genome)
                    && cur_layers[j].genome.has_vib == orig.genome.has_vib
                    && cur_layers[j].genome.vibdelay == orig.genome.vibdelay
                    && cur_layers[j].genome.vib_cmp == orig.genome.vib_cmp
                    && cur_layers[j].genome.vib_shift == orig.genome.vib_shift
            })
            .collect()
    } else {
        Vec::new()
    };

    Some((k, cand, synth_changed, synced_followers))
}

pub(super) fn build_fixed_sums_for_layers<const K: usize>(
    cur_layers: &[CrossSidLayerSpec; K],
    layer_wavs: &[Vec<Vec<f32>>; K],
    layer_peaks: &[Vec<f32>; K],
    layer_raw_peaks: &[Vec<f32>; K],
    n_s: usize,
) -> [(Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32); K] {
    std::array::from_fn(|k| {
        let mut fixed_sum: Vec<Vec<f32>> = (0..n_s)
            .map(|i| {
                let min_l = (0..K)
                    .filter(|&j| j != k)
                    .map(|j| layer_wavs[j][i].len())
                    .min()
                    .unwrap_or(0);
                vec![0.0f32; min_l]
            })
            .collect();
        let mut fixed_peaks = vec![0.0f32; n_s];
        let mut fixed_raw_peaks = vec![0.0f32; n_s];
        let mut fixed_gain = 0.0f32;
        for j in 0..K {
            if j == k {
                continue;
            }
            let gj = layer_vol_to_gain(cur_layers[j].vol);
            fixed_gain += gj;
            for i in 0..n_s {
                if layer_peaks[j][i] > fixed_peaks[i] {
                    fixed_peaks[i] = layer_peaks[j][i];
                }
                let rj = layer_raw_peaks[j][i];
                if rj > 1.0 {
                    fixed_raw_peaks[i] = fixed_raw_peaks[i].max(rj * gj);
                }
                let n = fixed_sum[i].len();
                for t in 0..n {
                    fixed_sum[i][t] += gj * layer_wavs[j][i][t];
                }
            }
        }
        (fixed_sum, fixed_peaks, fixed_raw_peaks, fixed_gain)
    })
}

#[inline]
fn cross_layers_cache_key<const K: usize>(layers: &[CrossSidLayerSpec; K]) -> u64 {
    let mut h = 0xCBF2_9CE4_8422_2325u64;
    for l in layers {
        for &b in &[
            l.genome.ad,
            l.genome.sr,
            l.genome.gatetimer,
            l.genome.firstwave,
            l.genome.wt_len,
            l.genome.wt_wave[0],
            l.genome.wt_note[0],
            l.genome.wt_wave[1],
            l.genome.wt_note[1],
            (l.genome.pt_init & 0xFF) as u8,
            (l.genome.pt_init >> 8) as u8,
            l.filter.filt_enabled,
            l.filter.filt_mode,
            l.filter.filt_cutoff,
            l.filter.filt_res,
            l.vol,
            (l.detune_cents * 10.0).round() as i32 as u8,
        ] {
            h ^= b as u64;
            h = h.wrapping_mul(0x0100_0000_01B3);
        }
    }
    h
}

#[inline]
fn record_top_cross_layers<const K: usize>(
    top: &mut Vec<(f32, [CrossSidLayerSpec; K])>,
    loss: f32,
    layers: [CrossSidLayerSpec; K],
    max_k: usize,
) {
    if !loss.is_finite() {
        return;
    }
    let key = cross_layers_cache_key(&layers);
    if let Some(pos) = top.iter().position(|(_, l)| cross_layers_cache_key(l) == key) {
        if loss < top[pos].0 {
            top[pos] = (loss, layers);
        }
    } else if top.len() < max_k {
        top.push((loss, layers));
    } else if let Some((w_i, w_l)) = top
        .iter()
        .enumerate()
        .max_by(|a, b| a.1 .0.total_cmp(&b.1 .0))
        .map(|(i, x)| (i, x.0))
    {
        if loss < w_l {
            top[w_i] = (loss, layers);
        }
    }
}

#[allow(clippy::too_many_arguments)]
pub(super) fn joint_multi_chip_sa_lockstep_cuda<const K: usize>(
    starts: &[([CrossSidLayerSpec; K], u64)],
    n_steps: usize,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
    use_par: bool,
) -> Vec<(f32, [CrossSidLayerSpec; K])> {
    if starts.is_empty() {
        return Vec::new();
    }
    let ms = multispeed.max(0);
    let n_s = samples.len();
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let n_seeds = starts.len();

    struct SeedState<const K: usize> {
        cur_layers: [CrossSidLayerSpec; K],
        layer_wavs: [Vec<Vec<f32>>; K],
        layer_peaks: [Vec<f32>; K],
        layer_raw_peaks: [Vec<f32>; K],
        fixed_for_layer: [(Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32); K],
        cur_loss: f32,
        best_loss: f32,
        plateau_best_loss: f32,
        sig_best_loss: f32,
        best_layers: [CrossSidLayerSpec; K],
        no_improve_steps: usize,
        no_sig_steps: usize,
        last_reanchor_no_improve: usize,
        reanchor_count: usize,
        top_local: Vec<(f32, [CrossSidLayerSpec; K])>,
        active: bool,
        rng: SmallRng,
    }

    // Batch-render all initial layer waveforms together in ONE GPU call if big enough!
    let mut init_jobs_with_idx: Vec<(usize, crate::cuda_backend::GpuNoteJob)> =
        Vec::with_capacity(n_seeds * K * n_s);
    let mut init_layers_vec: Vec<[CrossSidLayerSpec; K]> = Vec::with_capacity(n_seeds);
    for (s_i, &(mut cur_layers, _)) in starts.iter().enumerate() {
        for k in 1..K {
            strip_ringmod_sync_bits(&mut cur_layers[k].genome);
            cur_layers[k].vol = cur_layers[k].vol.clamp(1, 15);
        }
        cur_layers[0].vol = cur_layers[0].vol.clamp(1, 15);
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        for k in 0..K {
            let f_opt = active_filter_opt(&cur_layers[k].filter);
            for (samp_i, s) in samples.iter().enumerate() {
                let vf = renderer.build_voice_frames_ex(
                    &cur_layers[k].genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    cur_layers[k].detune_cents,
                );
                let job_i = (s_i * K + k) * n_s + samp_i;
                init_jobs_with_idx.push((
                    job_i,
                    build_gpu_note_job_with_filter(&vf, &cur_layers[k].genome, f_opt, renderer, true, s.midi_pitch),
                ));
            }
        }
        init_layers_vec.push(cur_layers);
    }

    let rendered_init = if !samples.is_empty() {
        try_render_note_jobs_cuda(init_jobs_with_idx, renderer, aa_decim)
    } else {
        None
    };

    let mut states: Vec<SeedState<K>> = Vec::with_capacity(n_seeds);
    for (s_i, &(_, seed_u64)) in starts.iter().enumerate() {
        let cur_layers = init_layers_vec[s_i];
        let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
        let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
        let mut layer_raw_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
        if let Some((ref all_w, ref all_p, ref all_rp)) = rendered_init {
            for k in 0..K {
                let base = (s_i * K + k) * n_s;
                layer_wavs[k] = all_w[base..base + n_s].to_vec();
                layer_peaks[k] = all_p[base..base + n_s].to_vec();
                layer_raw_peaks[k] = all_rp[base..base + n_s].to_vec();
            }
        } else {
            for k in 0..K {
                let (w, p, rp) = render_layer_wavs_with_peak(
                    &cur_layers[k].genome,
                    &cur_layers[k].filter,
                    cur_layers[k].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                layer_wavs[k] = w;
                layer_peaks[k] = p;
                layer_raw_peaks[k] = rp;
            }
        }
        let cur_loss = eval_joint_layers_with_cache(
            &layer_wavs,
            &layer_peaks,
            &layer_raw_peaks,
            &cur_layers,
            None,
            samples,
            ref_feats,
            &dyns,
            renderer.sr,
            multispeed,
            brightness,
        );
        let fixed_for_layer = build_fixed_sums_for_layers(
            &cur_layers,
            &layer_wavs,
            &layer_peaks,
            &layer_raw_peaks,
            n_s,
        );
        states.push(SeedState {
            cur_layers,
            layer_wavs,
            layer_peaks,
            layer_raw_peaks,
            fixed_for_layer,
            cur_loss,
            best_loss: cur_loss,
            plateau_best_loss: cur_loss,
            sig_best_loss: cur_loss,
            best_layers: cur_layers,
            no_improve_steps: 0,
            no_sig_steps: 0,
            last_reanchor_no_improve: 0,
            reanchor_count: 0,
            top_local: vec![(cur_loss, cur_layers)],
            active: true,
            rng: SmallRng::seed_from_u64(seed_u64),
        });
    }

    if n_steps == 0 || samples.is_empty() {
        return states.into_iter().map(|s| (s.best_loss, s.best_layers)).collect();
    }

    let t_start = 0.040f32;
    let t_end = 0.0015f32;
    let denom = (n_steps.saturating_sub(1)).max(1) as f32;
    let m_props = 24usize;
    let step_adv = 12usize;
    let (plateau_patience, explore_steps, sig_patience) = sa_patience_params(n_steps);
    let funnel_enabled = n_seeds >= 4;
    let (cp_steps, recent_improve_grace) = funnel_checkpoints(n_steps);
    let mut next_cp = 0usize;

    let (min_p, max_p) = sample_pitch_bounds(samples);
    let max_nf = max_rendered_note_frames(samples, ref_feats, ms);
    let mut step = 0usize;
    while step < n_steps {
        let hit_cp = funnel_enabled && next_cp < cp_steps.len() && step >= cp_steps[next_cp];
        if hit_cp {
            let active_losses: Vec<(usize, f32, usize)> = states
                .iter()
                .enumerate()
                .filter(|(_, s)| s.active)
                .map(|(i, s)| (i, s.best_loss, s.no_improve_steps))
                .collect();
            let (donors, laggards) = select_funnel_laggards(&active_losses, recent_improve_grace);
            if next_cp < 2 && !donors.is_empty() && !laggards.is_empty() {
                let donor_snaps: Vec<[CrossSidLayerSpec; K]> =
                    donors.iter().map(|&di| states[di].best_layers).collect();
                for (li_pos, &idx) in laggards.iter().enumerate() {
                    let base_d = donor_snaps[li_pos % donor_snaps.len()];
                    let other_d = donor_snaps[(li_pos + 1) % donor_snaps.len()];
                    let st = &mut states[idx];
                    let mut new_layers = base_d;
                    for k in 0..K {
                        if donor_snaps.len() >= 2 && st.rng.random_bool(0.5) {
                            new_layers[k] = other_d[k];
                        }
                    }
                    if let Some((mk, mc, _, followers)) =
                        propose_joint_layer_mutation(&new_layers, &mut st.rng, ms, min_p, max_p, max_nf)
                    {
                        new_layers[mk] = mc;
                        for &j in &followers {
                            sync_vibrato_from_primary(&mut new_layers[j].genome, &mc.genome);
                        }
                    }
                    for k in 1..K {
                        strip_ringmod_sync_bits(&mut new_layers[k].genome);
                        new_layers[k].vol = new_layers[k].vol.clamp(1, 15);
                    }
                    let mut nw_arr: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
                    let mut np_arr: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
                    let mut nrp_arr: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
                    for k in 0..K {
                        let (nw, np, nrp) = render_layer_wavs_with_peak(
                            &new_layers[k].genome,
                            &new_layers[k].filter,
                            new_layers[k].detune_cents,
                            samples,
                            ref_feats,
                            renderer,
                            aa_decim,
                        );
                        nw_arr[k] = nw;
                        np_arr[k] = np;
                        nrp_arr[k] = nrp;
                    }
                    let new_l = eval_joint_layers_with_cache(
                        &nw_arr,
                        &np_arr,
                        &nrp_arr,
                        &new_layers,
                        None,
                        samples,
                        ref_feats,
                        &dyns,
                        renderer.sr,
                        multispeed,
                        brightness,
                    );
                    st.cur_layers = new_layers;
                    st.layer_wavs = nw_arr;
                    st.layer_peaks = np_arr;
                    st.layer_raw_peaks = nrp_arr;
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &st.layer_raw_peaks,
                        n_s,
                    );
                    st.cur_loss = new_l;
                    if new_l.is_finite() {
                        st.plateau_best_loss = new_l;
                        st.sig_best_loss = new_l;
                        if new_l < st.best_loss {
                            st.best_loss = new_l;
                            st.best_layers = new_layers;
                        }
                        record_top_cross_layers(&mut st.top_local, new_l, new_layers, 6);
                    }
                    st.no_improve_steps = 0;
                    st.no_sig_steps = 0;
                    st.last_reanchor_no_improve = 0;
                }
            } else {
                for idx in laggards {
                    states[idx].active = false;
                }
            }
            next_cp += 1;
        }

        let active_cnt = states.iter().filter(|s| s.active).count();
        if active_cnt == 0 {
            break;
        }
        let j_stage = if K == 2 { SUBSTAGE_CROSS_2V } else { SUBSTAGE_CROSS_3V };
        let j_pct = (20 + ((step * 70) / n_steps.max(1))).min(90) as u8;
        let j_best = states.iter().map(|s| s.best_loss).fold(f32::INFINITY, f32::min);
        let frac = (step as f32) / denom;
        let temp = t_start * (t_end / t_start).powf(frac);
        report_subprogress(
            j_stage,
            j_pct,
            active_cnt.min(255) as u8,
            n_seeds.min(255) as u8,
            j_best,
        );
        super::search_1v::report_worker_top_losses(
            step + 1,
            n_steps,
            temp as f64,
            states.iter().filter(|s| s.active).map(|s| s.best_loss),
        );

        // Track best evaluated proposal per seed
        struct PropResult<const K: usize> {
            seed_idx: usize,
            k: usize,
            cand: CrossSidLayerSpec,
            synth_changed: bool,
            followers: Vec<usize>,
            loss: f32,
        }

        let mut per_seed_best: Vec<Option<PropResult<K>>> = (0..n_seeds).map(|_| None).collect();
        let mut gpu_jobs: Vec<crate::cuda_backend::GpuNoteJob> =
            Vec::with_capacity(n_seeds * m_props * n_s);
        // (seed_idx, k, cand, fg_idx, lg_idx, synth_changed)
        let mut gpu_cands: Vec<(usize, usize, CrossSidLayerSpec, usize, usize, bool)> =
            Vec::with_capacity(n_seeds * m_props);
        let mut unchanged_lg: Vec<[Option<usize>; K]> = vec![[None; K]; n_seeds];
        let mut n_gpu_layer_groups = 0usize;

        for (s_i, st) in states.iter_mut().enumerate() {
            if !st.active {
                continue;
            }
            for _ in 0..m_props {
                let Some((k, cand, synth_changed, synced_followers)) =
                    propose_joint_layer_mutation(&st.cur_layers, &mut st.rng, ms, min_p, max_p, max_nf)
                else {
                    continue;
                };
                if !synced_followers.is_empty() {
                    let saved_layers = st.cur_layers;
                    let mut tmp_layers = saved_layers;
                    tmp_layers[0] = cand;
                    let mut f_wavs = st.layer_wavs.clone();
                    let mut f_peaks = st.layer_peaks.clone();
                    let mut f_raw_peaks = st.layer_raw_peaks.clone();
                    let (nw0, np0, nrp0) = render_layer_wavs_with_peak(
                        &cand.genome,
                        &cand.filter,
                        cand.detune_cents,
                        samples,
                        ref_feats,
                        renderer,
                        aa_decim,
                    );
                    f_wavs[0] = nw0;
                    f_peaks[0] = np0;
                    f_raw_peaks[0] = nrp0;
                    for &j in &synced_followers {
                        sync_vibrato_from_primary(&mut tmp_layers[j].genome, &cand.genome);
                        let (nwj, npj, nrpj) = render_layer_wavs_with_peak(
                            &tmp_layers[j].genome,
                            &tmp_layers[j].filter,
                            tmp_layers[j].detune_cents,
                            samples,
                            ref_feats,
                            renderer,
                            aa_decim,
                        );
                        f_wavs[j] = nwj;
                        f_peaks[j] = npj;
                        f_raw_peaks[j] = nrpj;
                    }
                    let l = eval_joint_layers_with_cache(
                        &f_wavs,
                        &f_peaks,
                        &f_raw_peaks,
                        &tmp_layers,
                        None,
                        samples,
                        ref_feats,
                        &dyns,
                        renderer.sr,
                        multispeed,
                        brightness,
                    );
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: true,
                            followers: synced_followers,
                            loss: l,
                        });
                    }
                } else if !synth_changed {
                    let lg_idx = if let Some(cached_lg) = unchanged_lg[s_i][k] {
                        cached_lg
                    } else {
                        let base_spec = &st.cur_layers[k];
                        let f_opt = active_filter_opt(&base_spec.filter);
                        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                        for s in samples {
                            let vf = renderer.build_voice_frames_ex(
                                &base_spec.genome,
                                s.midi_pitch,
                                s.gate_sec as f64,
                                s.velocity_dyn as f64,
                                1,
                                true,
                                None,
                                exact_sec,
                                base_spec.detune_cents,
                            );
                            gpu_jobs.push(build_gpu_note_job_with_filter(
                                &vf,
                                &base_spec.genome,
                                f_opt,
                                renderer,
                                true,
                                s.midi_pitch,
                            ));
                        }
                        let new_lg = n_gpu_layer_groups;
                        n_gpu_layer_groups += 1;
                        unchanged_lg[s_i][k] = Some(new_lg);
                        new_lg
                    };
                    let fg_idx = s_i * K + k;
                    gpu_cands.push((s_i, k, cand, fg_idx, lg_idx, false));
                } else {
                    let f_opt = active_filter_opt(&cand.filter);
                    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                    for s in samples {
                        let vf = renderer.build_voice_frames_ex(
                            &cand.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            cand.detune_cents,
                        );
                        gpu_jobs.push(build_gpu_note_job_with_filter(&vf, &cand.genome, f_opt, renderer, true, s.midi_pitch));
                    }
                    let lg_idx = n_gpu_layer_groups;
                    n_gpu_layer_groups += 1;
                    let fg_idx = s_i * K + k;
                    gpu_cands.push((s_i, k, cand, fg_idx, lg_idx, true));
                }
            }
        }

        if !gpu_cands.is_empty() {
            let mut fixed_groups: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = Vec::with_capacity(n_seeds * K);
            for st in &states {
                for k in 0..K {
                    let (ref fw, ref fp, ref frp, fg) = st.fixed_for_layer[k];
                    fixed_groups.push((fw.as_slice(), fp.as_slice(), frp.as_slice(), fg));
                }
            }
            let mix_cands: Vec<(usize, usize, u8, &SidGenome)> = gpu_cands
                .iter()
                .map(|&(s_i, k, ref cand, fg_idx, lg_idx, _)| {
                    let primary_g1 = if k == 0 {
                        &cand.genome
                    } else {
                        &states[s_i].cur_layers[0].genome
                    };
                    (lg_idx, fg_idx, cand.vol, primary_g1)
                })
                .collect();

            let _ts = CrossSidTraceScope::enter("joint_sa");
            let gpu_losses = try_eval_cross_sid_mix_batches_cuda(
                &gpu_jobs,
                &fixed_groups,
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            );
            if let Some(losses) = gpu_losses {
                for ((s_i, k, cand, _, _, sc), l) in gpu_cands.into_iter().zip(losses.into_iter()) {
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: sc,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                }
            } else {
                for (s_i, k, cand, fg_idx, _, sc) in gpu_cands {
                    let l = if !sc {
                        let mut tmp_layers = states[s_i].cur_layers;
                        tmp_layers[k].vol = cand.vol;
                        eval_joint_layers_with_cache(
                            &states[s_i].layer_wavs,
                            &states[s_i].layer_peaks,
                            &states[s_i].layer_raw_peaks,
                            &tmp_layers,
                            None,
                            samples,
                            ref_feats,
                            &dyns,
                            renderer.sr,
                            multispeed,
                            brightness,
                        )
                    } else {
                        let (ref fw, ref fp, ref frp, fg) = fixed_groups[fg_idx];
                        let primary_opt = if k == 0 { None } else { Some(&states[s_i].cur_layers[0].genome) };
                        eval_layer_against_fixed(
                            &cand.genome,
                            &cand.filter,
                            cand.detune_cents,
                            cand.vol,
                            fw,
                            fp,
                            frp,
                            fg,
                            primary_opt,
                            samples,
                            ref_feats,
                            multispeed,
                            brightness,
                            renderer,
                            aa_decim,
                            false,
                        )
                    };
                    if per_seed_best[s_i].as_ref().map_or(true, |b| l < b.loss) {
                        per_seed_best[s_i] = Some(PropResult {
                            seed_idx: s_i,
                            k,
                            cand,
                            synth_changed: sc,
                            followers: Vec::new(),
                            loss: l,
                        });
                    }
                }
            }
        }

        // Apply Metropolis accept & batch-render winning synth updates to keep layer_wavs current
        let mut accepted_renders: Vec<(usize, usize)> = Vec::new();
        for prop_opt in per_seed_best {
            let Some(prop) = prop_opt else { continue };
            let st = &mut states[prop.seed_idx];
            if !st.active {
                continue;
            }
            let accept = prop.loss <= st.cur_loss
                || (temp > 1e-6 && st.rng.random::<f32>() < ((st.cur_loss - prop.loss) / temp).exp());
            if accept {
                st.cur_loss = prop.loss;
                st.cur_layers[prop.k] = prop.cand;
                for &j in &prop.followers {
                    sync_vibrato_from_primary(&mut st.cur_layers[j].genome, &prop.cand.genome);
                    accepted_renders.push((prop.seed_idx, j));
                }
                if prop.synth_changed {
                    accepted_renders.push((prop.seed_idx, prop.k));
                } else {
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &st.layer_raw_peaks,
                        n_s,
                    );
                }
                if prop.loss.is_finite() {
                    record_top_cross_layers(&mut st.top_local, prop.loss, st.cur_layers, 6);
                }
                if prop.loss < st.best_loss {
                    st.best_loss = prop.loss;
                    st.best_layers = st.cur_layers;
                }
            }
            if prop.loss.is_finite() && prop.loss < st.plateau_best_loss - 1e-4 {
                st.plateau_best_loss = prop.loss;
                st.no_improve_steps = 0;
            } else {
                st.no_improve_steps += step_adv;
            }
            if prop.loss.is_finite() && prop.loss < st.sig_best_loss - 0.002 {
                st.sig_best_loss = prop.loss;
                st.no_sig_steps = 0;
            } else {
                st.no_sig_steps += step_adv;
            }

            let reanchor_interval = (plateau_patience / 2).max(step_adv);
            if st.no_improve_steps >= plateau_patience
                || (step >= explore_steps && st.no_sig_steps >= sig_patience)
            {
                st.active = false;
            } else if st.no_improve_steps == 0 {
                st.last_reanchor_no_improve = 0;
            } else if st.no_improve_steps >= st.last_reanchor_no_improve + reanchor_interval {
                st.last_reanchor_no_improve = st.no_improve_steps;
                if let Some((ra_loss, ra_layers)) = select_reanchor_candidate(
                    &st.cur_layers,
                    st.best_loss,
                    &st.best_layers,
                    &st.top_local,
                    st.reanchor_count,
                    cross_layers_cache_key,
                ) {
                    st.cur_layers = ra_layers;
                    st.cur_loss = ra_loss;
                    for lk in 0..K {
                        accepted_renders.push((prop.seed_idx, lk));
                    }
                }
                st.reanchor_count += 1;
            }
        }

        if !accepted_renders.is_empty() {
            let mut upd_seeds = vec![false; n_seeds];
            for &(s_i, _) in &accepted_renders {
                upd_seeds[s_i] = true;
            }
            let total_acc_jobs = accepted_renders.len() * n_s;
            let acc_cuda = if crate::cuda_backend::global_cuda_engine()
                .is_some_and(|cuda| cuda.has_gpu_feature_extraction() || cuda.has_cross_sid_mix_gpu())
            {
                let mut jobs_with_idx = Vec::with_capacity(total_acc_jobs);
                let exact_sec = uniform_exact_total_sec(samples, ref_feats);
                for (r_idx, &(s_i, lk)) in accepted_renders.iter().enumerate() {
                    let spec = &states[s_i].cur_layers[lk];
                    let f_opt = active_filter_opt(&spec.filter);
                    for (samp_i, s) in samples.iter().enumerate() {
                        let vf = renderer.build_voice_frames_ex(
                            &spec.genome,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            true,
                            None,
                            exact_sec,
                            spec.detune_cents,
                        );
                        jobs_with_idx.push((
                            r_idx * n_s + samp_i,
                            build_gpu_note_job_with_filter(&vf, &spec.genome, f_opt, renderer, true, s.midi_pitch),
                        ));
                    }
                }
                try_render_note_jobs_cuda(jobs_with_idx, renderer, aa_decim)
            } else {
                None
            };

            if let Some((all_w, all_p, all_rp)) = acc_cuda {
                for (r_idx, &(s_i, lk)) in accepted_renders.iter().enumerate() {
                    let base = r_idx * n_s;
                    states[s_i].layer_wavs[lk] = all_w[base..base + n_s].to_vec();
                    states[s_i].layer_peaks[lk] = all_p[base..base + n_s].to_vec();
                    states[s_i].layer_raw_peaks[lk] = all_rp[base..base + n_s].to_vec();
                }
            } else {
                for &(s_i, lk) in &accepted_renders {
                    let spec = &states[s_i].cur_layers[lk];
                    let (nw, np, nrp) = render_layer_wavs_with_peak(
                        &spec.genome,
                        &spec.filter,
                        spec.detune_cents,
                        samples,
                        ref_feats,
                        renderer,
                        aa_decim,
                    );
                    states[s_i].layer_wavs[lk] = nw;
                    states[s_i].layer_peaks[lk] = np;
                    states[s_i].layer_raw_peaks[lk] = nrp;
                }
            }
            for s_i in 0..n_seeds {
                if upd_seeds[s_i] {
                    let st = &mut states[s_i];
                    st.fixed_for_layer = build_fixed_sums_for_layers(
                        &st.cur_layers,
                        &st.layer_wavs,
                        &st.layer_peaks,
                        &st.layer_raw_peaks,
                        n_s,
                    );
                }
            }
        }

        step += step_adv;
    }

    let j_stage = if K == 2 { SUBSTAGE_CROSS_2V } else { SUBSTAGE_CROSS_3V };
    let j_best = states.iter().map(|s| s.best_loss).fold(f32::INFINITY, f32::min);
    report_subprogress(j_stage, 90, n_seeds.min(255) as u8, n_seeds.min(255) as u8, j_best);
    clear_worker_detail();

    states.into_iter().map(|s| (s.best_loss, s.best_layers)).collect()
}

#[allow(clippy::too_many_arguments)]
pub(super) fn joint_multi_chip_sa<const K: usize>(
    init_layers: [CrossSidLayerSpec; K],
    seed: u64,
    n_steps: usize,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> (f32, [CrossSidLayerSpec; K]) {
    let ms = multispeed.max(0);
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();

    let mut cur_layers = init_layers;
    for k in 1..K {
        strip_ringmod_sync_bits(&mut cur_layers[k].genome);
        cur_layers[k].vol = cur_layers[k].vol.clamp(1, 15);
    }
    cur_layers[0].vol = cur_layers[0].vol.clamp(1, 15);

    let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_raw_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    for k in 0..K {
        let (w, p, rp) = render_layer_wavs_with_peak(
            &cur_layers[k].genome,
            &cur_layers[k].filter,
            cur_layers[k].detune_cents,
            samples,
            ref_feats,
            renderer,
            aa_decim,
        );
        layer_wavs[k] = w;
        layer_peaks[k] = p;
        layer_raw_peaks[k] = rp;
    }

    let mut cur_loss = eval_joint_layers_with_cache(
        &layer_wavs,
        &layer_peaks,
        &layer_raw_peaks,
        &cur_layers,
        None,
        samples,
        ref_feats,
        &dyns,
        renderer.sr,
        multispeed,
        brightness,
    );
    let mut best_loss = cur_loss;
    let mut best_layers = cur_layers;

    if n_steps == 0 || samples.is_empty() {
        return (best_loss, best_layers);
    }

    let mut rng = SmallRng::seed_from_u64(seed);
    let t_start = 0.040f32;
    let t_end = 0.0015f32;
    let denom = (n_steps.saturating_sub(1)).max(1) as f32;
    let (plateau_patience, explore_steps, sig_patience) = sa_patience_params(n_steps);
    let mut plateau_best_loss = best_loss;
    let mut sig_best_loss = best_loss;
    let mut no_improve = 0usize;
    let mut no_sig_improve = 0usize;
    let mut last_reanchor_no_improve = 0usize;
    let mut reanchor_count = 0usize;
    let mut top_local: Vec<(f32, [CrossSidLayerSpec; K])> = vec![(best_loss, cur_layers)];

    let (min_p, max_p) = sample_pitch_bounds(samples);
    let max_nf = max_rendered_note_frames(samples, ref_feats, ms);
    for step in 0..n_steps {
        if no_improve >= plateau_patience || (step >= explore_steps && no_sig_improve >= sig_patience) {
            break;
        }
        let reanchor_interval = (plateau_patience / 2).max(6);
        if no_improve > 0 && no_improve >= last_reanchor_no_improve + reanchor_interval {
            last_reanchor_no_improve = no_improve;
            if let Some((ra_loss, ra_layers)) = select_reanchor_candidate(
                &cur_layers,
                best_loss,
                &best_layers,
                &top_local,
                reanchor_count,
                cross_layers_cache_key,
            ) {
                cur_layers = ra_layers;
                cur_loss = ra_loss;
                for lk in 0..K {
                    let (nw, np, nrp) = render_layer_wavs_with_peak(
                        &cur_layers[lk].genome,
                        &cur_layers[lk].filter,
                        cur_layers[lk].detune_cents,
                        samples,
                        ref_feats,
                        renderer,
                        aa_decim,
                    );
                    layer_wavs[lk] = nw;
                    layer_peaks[lk] = np;
                    layer_raw_peaks[lk] = nrp;
                }
            }
            reanchor_count += 1;
        }
        let frac = (step as f32) / denom;
        let temp = t_start * (t_end / t_start).powf(frac);

        let Some((k, cand, synth_changed, synced_followers)) =
            propose_joint_layer_mutation(&cur_layers, &mut rng, ms, min_p, max_p, max_nf)
        else {
            continue;
        };
        let orig = cur_layers[k];

        if !synced_followers.is_empty() {
            let saved_layers = cur_layers;
            let mut follower_renders: Vec<(usize, Vec<Vec<f32>>, Vec<f32>, Vec<f32>)> =
                Vec::with_capacity(synced_followers.len() + 1);
            let (nw0, np0, nrp0) = render_layer_wavs_with_peak(
                &cand.genome,
                &cand.filter,
                cand.detune_cents,
                samples,
                ref_feats,
                renderer,
                aa_decim,
            );
            cur_layers[0] = cand;
            follower_renders.push((0, nw0, np0, nrp0));
            for &j in &synced_followers {
                sync_vibrato_from_primary(&mut cur_layers[j].genome, &cand.genome);
                let (nwj, npj, nrpj) = render_layer_wavs_with_peak(
                    &cur_layers[j].genome,
                    &cur_layers[j].filter,
                    cur_layers[j].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                follower_renders.push((j, nwj, npj, nrpj));
            }
            let saved_wavs: Vec<(usize, Vec<Vec<f32>>, Vec<f32>, Vec<f32>)> = follower_renders
                .iter()
                .map(|&(j, _, _, _)| (j, layer_wavs[j].clone(), layer_peaks[j].clone(), layer_raw_peaks[j].clone()))
                .collect();
            for (j, nw, np, nrp) in follower_renders {
                layer_wavs[j] = nw;
                layer_peaks[j] = np;
                layer_raw_peaks[j] = nrp;
            }
            let cand_loss = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                &cur_layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            );
            let accept = cand_loss <= cur_loss
                || (temp > 1e-6 && rng.random::<f32>() < ((cur_loss - cand_loss) / temp).exp());
            if accept {
                cur_loss = cand_loss;
                if cand_loss.is_finite() {
                    record_top_cross_layers(&mut top_local, cand_loss, cur_layers, 6);
                }
                if cand_loss < best_loss {
                    best_loss = cand_loss;
                    best_layers = cur_layers;
                }
            } else {
                cur_layers = saved_layers;
                for (j, ow, op, orp) in saved_wavs {
                    layer_wavs[j] = ow;
                    layer_peaks[j] = op;
                    layer_raw_peaks[j] = orp;
                }
            }
            if cand_loss.is_finite() && cand_loss < plateau_best_loss - 1e-4 {
                plateau_best_loss = cand_loss;
                no_improve = 0;
                last_reanchor_no_improve = 0;
            } else {
                no_improve += 1;
            }
            if cand_loss.is_finite() && cand_loss < sig_best_loss - 0.002 {
                sig_best_loss = cand_loss;
                no_sig_improve = 0;
            } else {
                no_sig_improve += 1;
            }
            continue;
        }

        let (cand_loss, new_wp) = if synth_changed {
            let (nw, np, nrp) = render_layer_wavs_with_peak(
                &cand.genome,
                &cand.filter,
                cand.detune_cents,
                samples,
                ref_feats,
                renderer,
                aa_decim,
            );
            cur_layers[k] = cand;
            let l = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                &cur_layers,
                Some((k, &nw, &np, &nrp)),
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            );
            (l, Some((nw, np, nrp)))
        } else {
            cur_layers[k].vol = cand.vol;
            let l = eval_joint_layers_with_cache(
                &layer_wavs,
                &layer_peaks,
                &layer_raw_peaks,
                &cur_layers,
                None,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            );
            (l, None)
        };

        let accept = cand_loss <= cur_loss
            || (temp > 1e-6 && rng.random::<f32>() < ((cur_loss - cand_loss) / temp).exp());
        if accept {
            cur_loss = cand_loss;
            if let Some((nw, np, nrp)) = new_wp {
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
                layer_raw_peaks[k] = nrp;
            }
            if cand_loss.is_finite() {
                record_top_cross_layers(&mut top_local, cand_loss, cur_layers, 6);
            }
            if cand_loss < best_loss {
                best_loss = cand_loss;
                best_layers = cur_layers;
            }
        } else {
            cur_layers[k] = orig;
        }
        if cand_loss.is_finite() && cand_loss < plateau_best_loss - 1e-4 {
            plateau_best_loss = cand_loss;
            no_improve = 0;
            last_reanchor_no_improve = 0;
        } else {
            no_improve += 1;
        }
        if cand_loss.is_finite() && cand_loss < sig_best_loss - 0.002 {
            sig_best_loss = cand_loss;
            no_sig_improve = 0;
        } else {
            no_sig_improve += 1;
        }
    }

    (best_loss, best_layers)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn polish_joint_layers_vol_cutoff_res<const K: usize>(
    init_layers: [CrossSidLayerSpec; K],
    init_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    sub_stage: u8,
) -> (f32, [CrossSidLayerSpec; K]) {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let mut layers = init_layers;
    let mut cur_loss = init_loss;

    let use_par = should_use_rayon(opts.max_inner_threads);
    let n_s = samples.len();
    let mut layer_wavs: [Vec<Vec<f32>>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    let mut layer_raw_peaks: [Vec<f32>; K] = std::array::from_fn(|_| Vec::new());
    let init_cuda = if n_s > 0
        && crate::cuda_backend::global_cuda_engine()
            .is_some_and(|c| c.has_gpu_feature_extraction() || c.has_cross_sid_mix_gpu())
    {
        let mut jobs = Vec::with_capacity(K * n_s);
        let exact_sec = uniform_exact_total_sec(samples, ref_feats);
        for k in 0..K {
            let f_opt = active_filter_opt(&layers[k].filter);
            for (s_idx, s) in samples.iter().enumerate() {
                let vf = renderer.build_voice_frames_ex(
                    &layers[k].genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    layers[k].detune_cents,
                );
                jobs.push((
                    k * n_s + s_idx,
                    build_gpu_note_job_with_filter(&vf, &layers[k].genome, f_opt, renderer, true, s.midi_pitch),
                ));
            }
        }
        try_render_note_jobs_cuda(jobs, renderer, aa_decim)
    } else {
        None
    };
    if let Some((all_w, all_p, all_rp)) = init_cuda {
        for k in 0..K {
            let base = k * n_s;
            layer_wavs[k] = all_w[base..base + n_s].to_vec();
            layer_peaks[k] = all_p[base..base + n_s].to_vec();
            layer_raw_peaks[k] = all_rp[base..base + n_s].to_vec();
        }
    } else {
        for k in 0..K {
            let (w, p, rp) = render_layer_wavs_with_peak(
                &layers[k].genome,
                &layers[k].filter,
                layers[k].detune_cents,
                samples,
                ref_feats,
                renderer,
                aa_decim,
            );
            layer_wavs[k] = w;
            layer_peaks[k] = p;
            layer_raw_peaks[k] = rp;
        }
    }

    for k in 0..K {
        let pol_pct = (91 + (k * 8) / K.max(1)).min(98) as u8;
        report_subprogress(sub_stage, pol_pct, 1, 1, cur_loss);
        let mut fixed_sum = vec![vec![0.0f32; samples.first().map_or(0, |_| layer_wavs[0][0].len())]; samples.len()];
        let mut fixed_peaks = vec![0.0f32; samples.len()];
        let mut fixed_raw_peaks = vec![0.0f32; samples.len()];
        let mut fixed_gain = 0.0f32;
        for (i, _s) in samples.iter().enumerate() {
            let mut min_l = usize::MAX;
            for j in 0..K {
                if j != k {
                    min_l = min_l.min(layer_wavs[j][i].len());
                    fixed_peaks[i] = fixed_peaks[i].max(layer_peaks[j][i]);
                }
            }
            if min_l == usize::MAX {
                min_l = 0;
            }
            fixed_sum[i].resize(min_l, 0.0);
        }
        for j in 0..K {
            if j == k {
                continue;
            }
            let gj = layer_vol_to_gain(layers[j].vol);
            fixed_gain += gj;
            for i in 0..samples.len() {
                let rj = layer_raw_peaks[j][i];
                if rj > 1.0 {
                    fixed_raw_peaks[i] = fixed_raw_peaks[i].max(rj * gj);
                }
                let n = fixed_sum[i].len();
                for t in 0..n {
                    fixed_sum[i][t] += gj * layer_wavs[j][i][t];
                }
            }
        }

        // Quick GPU-coalesced cutoff + resonance polish on chip k in 1 batch
        let mut pending_combo_f: Option<FilterSpec> = None;
        if layers[k].filter.filt_enabled != 0 {
            let orig_f = layers[k].filter;
            let primary_opt = if k == 0 { None } else { Some(&layers[0].genome) };
            let mut f_tagged: Vec<(u8, FilterSpec)> = Vec::with_capacity(32);
            let mut seen_f: HashSet<Option<FilterCacheKey>> = HashSet::new();
            for &dc in &[-32i32, -24, -16, -12, -8, -6, -4, -2, 2, 4, 6, 8, 12, 16, 24, 32] {
                let mut f = orig_f;
                f.filt_cutoff = ((f.filt_cutoff as i32) + dc).clamp(0x10, 0xF4) as u8;
                if seen_f.insert(filter_cache_key(&f)) {
                    f_tagged.push((0, f));
                }
            }
            let kt = orig_f.filt_res & 0xF0;
            for r in 0u8..=15u8 {
                let cand_res = kt | (r & 0x0F);
                if cand_res != orig_f.filt_res {
                    let mut f = orig_f;
                    f.filt_res = cand_res;
                    if seen_f.insert(filter_cache_key(&f)) {
                        f_tagged.push((1, f));
                    }
                }
            }
            if !f_tagged.is_empty() {
                let f_cands: Vec<FilterSpec> = f_tagged.iter().map(|&(_, f)| f).collect();
                let losses = eval_filter_list_against_fixed(
                    &layers[k].genome,
                    layers[k].detune_cents,
                    layers[k].vol,
                    &f_cands,
                    &fixed_sum,
                    &fixed_peaks,
                    &fixed_raw_peaks,
                    fixed_gain,
                    primary_opt,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                    opts.max_inner_threads,
                );
                let mut best_cut: Option<(f32, u8)> = None;
                let mut best_res: Option<(f32, u8)> = None;
                for (&(ax, fspec), fl) in f_tagged.iter().zip(losses.into_iter()) {
                    if fl < cur_loss {
                        cur_loss = fl;
                        layers[k].filter = fspec;
                    }
                    if ax == 0 && best_cut.map_or(true, |(bl, _)| fl < bl) {
                        best_cut = Some((fl, fspec.filt_cutoff));
                    } else if ax == 1 && best_res.map_or(true, |(bl, _)| fl < bl) {
                        best_res = Some((fl, fspec.filt_res));
                    }
                }
                if let (Some((cl, c_val)), Some((rl, r_val))) = (best_cut, best_res) {
                    if cl < cur_loss + 0.01 && rl < cur_loss + 0.01 {
                        let mut combo_f = orig_f;
                        combo_f.filt_cutoff = c_val;
                        combo_f.filt_res = r_val;
                        if combo_f != layers[k].filter && combo_f != orig_f {
                            pending_combo_f = Some(combo_f);
                        }
                    }
                }
            }
        }

        // Exact 1..=15 $D418 volume polish (+ optional `combo_f` combined in 1 GPU batch)
        let primary_g1 = &layers[0].genome;
        let v_cands: Vec<u8> = (1u8..=15u8).filter(|&v| v != layers[k].vol).collect();
        let mut gpu_vol_done = false;
        let filter_pre_vol = layers[k].filter;
        if (!v_cands.is_empty() || pending_combo_f.is_some())
            && !samples.is_empty()
            && crate::cuda_backend::global_cuda_engine()
                .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval())
        {
            let f_opt = active_filter_opt(&filter_pre_vol);
            let mut layer_jobs = Vec::with_capacity(if pending_combo_f.is_some() { 2 * n_s } else { n_s });
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let vf_cache: Vec<crate::sid_model::VoiceFrameSequence> = samples
                .iter()
                .map(|s| {
                    renderer.build_voice_frames_ex(
                        &layers[k].genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        layers[k].detune_cents,
                    )
                })
                .collect();
            for s_idx in 0..n_s {
                layer_jobs.push(build_gpu_note_job_with_filter(
                    &vf_cache[s_idx],
                    &layers[k].genome,
                    f_opt,
                    renderer,
                    true,
                    samples[s_idx].midi_pitch,
                ));
            }
            let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = v_cands
                .iter()
                .map(|&v| (0usize, 0usize, v, primary_g1))
                .collect();
            let mut combo_vols = Vec::new();
            if let Some(cf) = pending_combo_f {
                let f_opt_cf = active_filter_opt(&cf);
                for s_idx in 0..n_s {
                    layer_jobs.push(build_gpu_note_job_with_filter(
                        &vf_cache[s_idx],
                        &layers[k].genome,
                        f_opt_cf,
                        renderer,
                        true,
                        samples[s_idx].midi_pitch,
                    ));
                }
                let cur_v = layers[k].vol;
                combo_vols.push(cur_v);
                let vm3 = ((cur_v as i32) - 3).clamp(1, 15) as u8;
                let vp3 = ((cur_v as i32) + 3).clamp(1, 15) as u8;
                if vm3 != cur_v {
                    combo_vols.push(vm3);
                }
                if vp3 != cur_v && vp3 != vm3 {
                    combo_vols.push(vp3);
                }
                for &cv in &combo_vols {
                    mix_cands.push((1usize, 0usize, cv, primary_g1));
                }
            }
            let _ts = CrossSidTraceScope::enter("polish_joint");
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &layer_jobs,
                &[(&fixed_sum, &fixed_peaks, &fixed_raw_peaks, fixed_gain)],
                &mix_cands,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer,
                aa_decim,
                use_par,
                false,
            ) {
                let n_v = v_cands.len();
                for (&v, &vl) in v_cands.iter().zip(losses[..n_v].iter()) {
                    if vl < cur_loss {
                        cur_loss = vl;
                        layers[k].vol = v;
                    }
                }
                if let Some(cf) = pending_combo_f {
                    for (&cv, &cl) in combo_vols.iter().zip(losses[n_v..].iter()) {
                        if cl < cur_loss {
                            cur_loss = cl;
                            layers[k].filter = cf;
                            layers[k].vol = cv;
                        }
                    }
                }
                gpu_vol_done = true;
            }
        }
        if layers[k].filter != init_layers[k].filter && (!gpu_vol_done || k + 1 < K) {
            let exact_sec = uniform_exact_total_sec(samples, ref_feats);
            let f_opt = active_filter_opt(&layers[k].filter);
            let jobs: Vec<(usize, crate::cuda_backend::GpuNoteJob)> = samples
                .iter()
                .enumerate()
                .map(|(s_idx, s)| {
                    let vf = renderer.build_voice_frames_ex(
                        &layers[k].genome,
                        s.midi_pitch,
                        s.gate_sec as f64,
                        s.velocity_dyn as f64,
                        1,
                        true,
                        None,
                        exact_sec,
                        layers[k].detune_cents,
                    );
                    (
                        s_idx,
                        build_gpu_note_job_with_filter(&vf, &layers[k].genome, f_opt, renderer, true, s.midi_pitch),
                    )
                })
                .collect();
            if let Some((nw, np, nrp)) = try_render_note_jobs_cuda(jobs, renderer, aa_decim) {
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
                layer_raw_peaks[k] = nrp;
            } else {
                let (nw, np, nrp) = render_layer_wavs_with_peak(
                    &layers[k].genome,
                    &layers[k].filter,
                    layers[k].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    aa_decim,
                );
                layer_wavs[k] = nw;
                layer_peaks[k] = np;
                layer_raw_peaks[k] = nrp;
            }
        }
        if !gpu_vol_done && !v_cands.is_empty() {
            let (vl, vv) = eval_rendered_layer_vols_ex(
                &layer_wavs[k],
                &layer_peaks[k],
                &layer_raw_peaks[k],
                &v_cands,
                &fixed_sum,
                &fixed_peaks,
                &fixed_raw_peaks,
                fixed_gain,
                primary_g1,
                samples,
                ref_feats,
                &dyns,
                multispeed,
                brightness,
                renderer.sr,
                false,
                use_par,
            );
            if vl < cur_loss {
                cur_loss = vl;
                layers[k].vol = vv;
            }
        }
        if k > 0 {
            strip_ringmod_sync_bits(&mut layers[k].genome);
        }
    }

    report_subprogress(sub_stage, 99, 1, 1, cur_loss);
    (cur_loss, layers)
}

#[inline]
pub(super) fn cross_sid_seed_hash(base_g1: &SidGenome, samples: &[NoteSample], tag: u64) -> u64 {
    let mut h = 0xCBF2_9CE4_8422_2325u64 ^ tag;
    for &b in &[
        base_g1.ad,
        base_g1.sr,
        base_g1.gatetimer,
        base_g1.wt_len,
        base_g1.wt_wave[0],
        (base_g1.pt_init & 0xFF) as u8,
        (base_g1.pt_init >> 8) as u8,
    ] {
        h ^= b as u64;
        h = h.wrapping_mul(0x0100_0000_01B3);
    }
    for s in samples {
        h ^= s.midi_pitch as u64;
        h = h.wrapping_mul(0x0100_0000_01B3);
    }
    h
}

pub(super) fn render_mix_feats<const K: usize>(
    layers: &[CrossSidLayerSpec; K],
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    renderer: &FastGt2SidRenderer,
    aa_decim: bool,
) -> Vec<AudioFeatures> {
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    samples
        .iter()
        .map(|s| {
            let mut layer_refs: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> =
                Vec::with_capacity(K);
            for l in layers {
                layer_refs.push((&l.genome, active_filter_opt(&l.filter), l.detune_cents, l.vol));
            }
            let (wav, ep, raw_peak) =
                render_cross_sid_mix_exact_with_peak(&layer_refs, s, renderer, aa_decim, exact_sec);
            compute_audio_features_with_peak(
                &wav,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep,
                Some(raw_peak),
                RESID_PATCH_FLAG_IS_REF,
            )
        })
        .collect()
}

pub(super) fn build_blue_island_layer_seeds(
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

    out
}

#[allow(clippy::too_many_arguments)]
pub fn refine_cross_sid_variants_with_buckets_ex(
    base_g1: &SidGenome,
    base_f1: &FilterSpec,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
    extra_1v_seeds: &[(SidGenome, FilterSpec)],
    extra_2v_seeds: &[(SidGenome, FilterSpec, SidGenome, FilterSpec, u8)],
    extra_3v_seeds: &[(SidGenome, FilterSpec, SidGenome, FilterSpec, SidGenome, FilterSpec, u8, u8)],
) -> CrossSidVariantsResult {
    // Run inner Cross-SID coordinate sweeps without expensive AA decimation;
    // final cross-layer evaluation still uses full AA when enabled.
    let aa_decim = false;
    let use_par = should_use_rayon(opts.max_inner_threads);

    if samples.is_empty() || ref_feats.len() != samples.len() {
        let base_f1_opt = active_filter_opt(base_f1);
        let base_1v_loss = eval_single_genome_ms_ex(
            base_g1,
            samples,
            ref_feats,
            base_f1_opt,
            1,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            false,
        );
        return CrossSidVariantsResult {
            cross_2v_loss: base_1v_loss,
            cross_2v_genomes: [*base_g1, SidGenome::default()],
            cross_2v_filters: [*base_f1, FilterSpec::default()],
            cross_2v_detune_cents: [0.0, 0.0],
            cross_2v_layer_vol: [15, 15],
            cross_3v_loss: base_1v_loss,
            cross_3v_genomes: [*base_g1, SidGenome::default(), SidGenome::default()],
            cross_3v_filters: [*base_f1, FilterSpec::default(), FilterSpec::default()],
            cross_3v_detune_cents: [0.0, 0.0, 0.0],
            cross_3v_layer_vol: [15, 15, 15],
            ..CrossSidVariantsResult::default()
        };
    }

    // Render baseline Layer 1 PCM ONCE (0.0 cents anchor pitch, vol = 15) and derive both
    // `feats_1v` and `base_1v_loss` directly without redundant re-renders.
    let (y1_base, ep1_base, rp1_base) =
        render_layer_wavs_with_peak(base_g1, base_f1, 0.0, samples, ref_feats, renderer, aa_decim);
    let base_f1_opt = active_filter_opt(base_f1);
    let feats_1v: Vec<AudioFeatures> = samples
        .iter()
        .enumerate()
        .map(|(i, s)| {
            let pflags = candidate_patch_flags(base_g1, base_f1_opt, &ref_feats[i], false);
            compute_audio_features_with_peak(
                &y1_base[i],
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep1_base[i],
                Some(rp1_base[i]),
                pflags,
            )
        })
        .collect();
    let sample_dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let base_1v_loss = compute_patch_loss_ms(
        ref_feats,
        &feats_1v,
        base_g1,
        &sample_dyns,
        brightness,
        ms_u8(multispeed),
    );
    let final_aa = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let canonical_1v_loss = if final_aa && !aa_decim {
        eval_single_genome_ms_ex(
            base_g1,
            samples,
            ref_feats,
            base_f1_opt,
            1,
            multispeed,
            brightness,
            renderer,
            true,
            false,
        )
    } else {
        base_1v_loss
    };

    let mut res = CrossSidVariantsResult {
        cross_2v_loss: canonical_1v_loss,
        cross_2v_genomes: [*base_g1, SidGenome::default()],
        cross_2v_filters: [*base_f1, FilterSpec::default()],
        cross_2v_detune_cents: [0.0, 0.0],
        cross_2v_layer_vol: [15, 15],
        cross_3v_loss: canonical_1v_loss,
        cross_3v_genomes: [*base_g1, SidGenome::default(), SidGenome::default()],
        cross_3v_filters: [*base_f1, FilterSpec::default(), FilterSpec::default()],
        cross_3v_detune_cents: [0.0, 0.0, 0.0],
        cross_3v_layer_vol: [15, 15, 15],
        ..CrossSidVariantsResult::default()
    };

    let (fixed_1_base, peaks_1_base, raw_peaks_1_base, gain_1_base) =
        scale_layer_wavs(&y1_base, &ep1_base, &rp1_base, 15);
    let library = build_cross_sid_candidate_library(base_g1, multispeed);

    // Compass-guided Blue-Island seeds + signal-driven SF2 peak extraction targeting 1-SID's spectral deficit
    let compass_1v = compute_tonal_diff_compass(ref_feats, &feats_1v, renderer.is_6581);
    let blue_2v_seeds = build_blue_island_layer_seeds(&compass_1v, base_g1, multispeed);
    let sf2_peak_2v_seeds = build_sf2_inharmonic_peak_seeds(
        samples,
        ref_feats,
        &feats_1v,
        base_g1,
        multispeed,
        renderer.sr,
        renderer.is_6581,
    );
    let mut lib_2v = library.clone();
    lib_2v.extend(blue_2v_seeds.iter().cloned());
    lib_2v.extend(sf2_peak_2v_seeds.iter().cloned());

    // --- Stage A: Layer 2 Residual Screening (fixed = y1 * g(15)) + Multi-Anchor (shared STFT bank!) ---
    report_subprogress(SUBSTAGE_CROSS_2V, 5, 1, 1, base_1v_loss);
    let mut ranked_anchors: Vec<(SidGenome, FilterSpec, f32, Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32)> = Vec::new();
    if opts.restarts >= 2 {
        let base_w0 = if base_g1.wt_len > 0 { base_g1.wt_wave[0] } else { 0x11 };
        let avg_pitch_st = ref_feats.iter().map(|f| f.tonal_pitch_st).sum::<f32>()
            / (ref_feats.len().max(1) as f32);
        let oct_shift = if avg_pitch_st.is_finite() && avg_pitch_st >= 10.0 {
            (((avg_pitch_st / 12.0).round() as i32) * 12).clamp(12, 48) as u8
        } else {
            0u8
        };
        let alt_waves: [u8; 4] = [0x11, 0x21, 0x41, 0x17];
        let note_shifts: [u8; 2] = if oct_shift > 0 { [0, oct_shift] } else { [0, 0] };
        let mut alt_anchors: Vec<(SidGenome, FilterSpec, f32)> = Vec::new();
        for &ns in &note_shifts {
            if ns == 0 && oct_shift > 0 && note_shifts[0] == note_shifts[1] {
                continue;
            }
            for &aw in &alt_waves {
                if aw == base_w0 && ns == 0 && base_g1.wt_len <= 1 {
                    continue;
                }
                let mut alt_g1 = *base_g1;
                let (eff_ad, eff_sr) = effective_adsr(base_g1);
                alt_g1.ad = eff_ad;
                alt_g1.sr = eff_sr;
                alt_g1.wt_len = 1;
                alt_g1.wt_loop = -1;
                alt_g1.wt_wave = [0; 16];
                alt_g1.wt_note = [0; 16];
                alt_g1.wt_wave[0] = aw;
                alt_g1.wt_note[0] = ns.min(0x5F);
                if aw == 0x17 {
                    alt_g1.ring_mod_ratio = if base_g1.ring_mod_ratio > 0.35 {
                        base_g1.ring_mod_ratio
                    } else {
                        1.498
                    };
                }
                enforce_nohr_noise_invariant(&mut alt_g1, multispeed);
                alt_anchors.push((alt_g1, FilterSpec::default(), 0.0));
            }
            if oct_shift == 0 {
                break;
            }
        }
        // Also seed clean low/sub-fundamental Triangle anchors directly from the SF2's dominant
        // spectral peaks (e.g. bell hum / sub-octave energy far below nominal MIDI pitch).
        let zero_feats: Vec<AudioFeatures> = ref_feats
            .iter()
            .map(|rf| {
                let mut z = rf.clone();
                z.sust_fine_spec = [0.0; 48];
                z
            })
            .collect();
        let sf2_pure_peaks = build_sf2_inharmonic_peak_seeds(
            samples,
            ref_feats,
            &zero_feats,
            base_g1,
            multispeed,
            renderer.sr,
            renderer.is_6581,
        );
        let mut sub_added = 0usize;
        let (eff_ad, _) = effective_adsr(base_g1);
        for cg in sf2_pure_peaks {
            if cg.detune_cents <= -600.0 && cg.genome.wt_wave[0] == 0x11 && cg.genome.ad == eff_ad {
                for f_sub in cg.filters.into_iter().take(2) {
                    alt_anchors.push((cg.genome, f_sub, cg.detune_cents));
                }
                sub_added += 1;
                if sub_added >= 2 {
                    break;
                }
            }
        }
        if !alt_anchors.is_empty() {
            for (alt_g1, alt_f1, alt_d1) in alt_anchors {
                let (y1_alt, ep1_alt, rp1_alt) =
                    render_layer_wavs_with_peak(&alt_g1, &alt_f1, alt_d1, samples, ref_feats, renderer, aa_decim);
                let (fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt) =
                    scale_layer_wavs(&y1_alt, &ep1_alt, &rp1_alt, 15);
                ranked_anchors.push((alt_g1, alt_f1, alt_d1, fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt));
            }
        }
    }

    let mut stage_a_anchors = Vec::with_capacity(1 + ranked_anchors.len());
    stage_a_anchors.push((
        fixed_1_base.as_slice(),
        peaks_1_base.as_slice(),
        raw_peaks_1_base.as_slice(),
        gain_1_base,
        base_g1,
        lib_2v.len(),
        Some((SUBSTAGE_CROSS_2V, 6, 13)),
    ));
    for (alt_g1, _, _, fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt) in &ranked_anchors {
        stage_a_anchors.push((
            fixed_1_alt.as_slice(),
            peaks_1_alt.as_slice(),
            raw_peaks_1_alt.as_slice(),
            *gain_1_alt,
            alt_g1,
            lib_2v.len(),
            None,
        ));
    }

    let stage_a_results: Vec<(f32, SidGenome, FilterSpec, f32, u8)> =
        if let Some(stft_res) = try_screen_cross_sid_anchors_stft(
            &lib_2v,
            &stage_a_anchors,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        ) {
            stft_res
        } else {
            let mut v = Vec::with_capacity(stage_a_anchors.len());
            v.push(screen_and_polish_cross_sid_layer(
                &lib_2v,
                &fixed_1_base,
                &peaks_1_base,
                &raw_peaks_1_base,
                gain_1_base,
                base_g1,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
                Some((SUBSTAGE_CROSS_2V, 6, 13)),
            ));
            for (alt_g1, _, _, fixed_1_alt, peaks_1_alt, raw_peaks_1_alt, gain_1_alt) in &ranked_anchors {
                v.push(screen_and_polish_cross_sid_layer(
                    &lib_2v,
                    fixed_1_alt,
                    peaks_1_alt,
                    raw_peaks_1_alt,
                    *gain_1_alt,
                    alt_g1,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    opts,
                    None,
                ));
            }
            v
        };

    let (mut best_a_loss, mut g2_2v_a, mut f2_2v_a, mut d2_2v_a, mut v2_2v_a) = stage_a_results[0];
    let mut best_anchor_g1 = *base_g1;
    let mut best_anchor_f1 = *base_f1;
    let mut best_anchor_d1 = 0.0f32;
    for (idx, &(alt_loss, ag2, af2, ad2, av2)) in stage_a_results.iter().skip(1).enumerate() {
        if alt_loss < best_a_loss {
            best_a_loss = alt_loss;
            best_anchor_g1 = ranked_anchors[idx].0;
            best_anchor_f1 = ranked_anchors[idx].1;
            best_anchor_d1 = ranked_anchors[idx].2;
            g2_2v_a = ag2;
            f2_2v_a = af2;
            d2_2v_a = ad2;
            v2_2v_a = av2;
        }
    }
    if opts.enable_greenfield != 0 {
        if let Some((gf_loss, gf_g1, gf_f1, gf_g2, gf_f2, gf_v2)) =
            super::greenfield_2v::try_greenfield_cross2v_pairs_ex(
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                best_a_loss,
                extra_1v_seeds,
            )
        {
            best_a_loss = gf_loss;
            best_anchor_g1 = gf_g1;
            best_anchor_f1 = gf_f1;
            best_anchor_d1 = 0.0;
            g2_2v_a = gf_g2;
            f2_2v_a = gf_f2;
            d2_2v_a = 0.0;
            v2_2v_a = gf_v2;
        }
    }
    let take_2v = (opts.restarts as usize).max(6);
    for &(eg1, ef1, eg2, ef2, ev2) in extra_2v_seeds.iter().take(take_2v) {
        let f1_opt = active_filter_opt(&ef1);
        let f2_opt = active_filter_opt(&ef2);
        let l = eval_cross_sid_layers_ms_ex(
            &[(&eg1, f1_opt, 0.0, 15), (&eg2, f2_opt, 0.0, ev2.clamp(1, 15))],
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            false,
        );
        if l < best_a_loss {
            best_a_loss = l;
            best_anchor_g1 = eg1;
            best_anchor_f1 = ef1;
            best_anchor_d1 = 0.0;
            g2_2v_a = eg2;
            f2_2v_a = ef2;
            d2_2v_a = 0.0;
            v2_2v_a = ev2.clamp(1, 15);
        }
    }
    report_subprogress(SUBSTAGE_CROSS_2V, 15, 1, 1, best_a_loss.min(base_1v_loss));

    // --- Stage B: Alternating Block-Coordinate Polish for Greedy 2-SID Seed ---
    let (y2_stage_a, ep2_stage_a, rp2_stage_a) =
        render_layer_wavs_with_peak(&g2_2v_a, &f2_2v_a, d2_2v_a, samples, ref_feats, renderer, aa_decim);
    let (fixed_2_a, peaks_2_a, raw_peaks_2_a, gain_2_a) =
        scale_layer_wavs(&y2_stage_a, &ep2_stage_a, &rp2_stage_a, v2_2v_a);
    let init_b1_loss = eval_layer_against_fixed(
        &best_anchor_g1,
        &best_anchor_f1,
        best_anchor_d1,
        15,
        &fixed_2_a,
        &peaks_2_a,
        &raw_peaks_2_a,
        gain_2_a,
        None,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        false,
    );
    let (loss_b1, g1_2v_g, f1_2v_g, d1_2v_g, v1_2v_g) = polish_cross_sid_layer(
        best_anchor_g1,
        best_anchor_f1,
        best_anchor_d1,
        15,
        init_b1_loss,
        &fixed_2_a,
        &peaks_2_a,
        &raw_peaks_2_a,
        gain_2_a,
        None,
        true,
        false,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );

    let (y1_2v_g, ep1_2v_g, rp1_2v_g) =
        render_layer_wavs_with_peak(&g1_2v_g, &f1_2v_g, d1_2v_g, samples, ref_feats, renderer, aa_decim);
    let (fixed_1_b, peaks_1_b, raw_peaks_1_b, gain_1_b) =
        scale_layer_wavs(&y1_2v_g, &ep1_2v_g, &rp1_2v_g, v1_2v_g);
    let (greedy_2v_loss, mut g2_2v_g, f2_2v_g, d2_2v_g, v2_2v_g) = polish_cross_sid_layer(
        g2_2v_a,
        f2_2v_a,
        d2_2v_a,
        v2_2v_a,
        loss_b1,
        &fixed_1_b,
        &peaks_1_b,
        &raw_peaks_1_b,
        gain_1_b,
        Some(&g1_2v_g),
        false,
        true,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
    );
    strip_ringmod_sync_bits(&mut g2_2v_g);

    let greedy_2v = [
        CrossSidLayerSpec {
            genome: g1_2v_g,
            filter: f1_2v_g,
            detune_cents: d1_2v_g,
            vol: v1_2v_g,
        },
        CrossSidLayerSpec {
            genome: g2_2v_g,
            filter: f2_2v_g,
            detune_cents: d2_2v_g,
            vol: v2_2v_g,
        },
    ];
    let (_spec_2v_loss, spec_2v) = build_analytical_2band_seed(
        base_g1,
        base_f1,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
    report_subprogress(SUBSTAGE_CROSS_2V, 18, 1, 1, greedy_2v_loss.min(_spec_2v_loss));

    // --- Cross-SID v3: Joint 2-Chip SA from both Greedy & Analytical 2-Band seeds ---
    let sa2_seed_g = cross_sid_seed_hash(base_g1, samples, 0x2A01);
    let sa2_seed_s = cross_sid_seed_hash(base_g1, samples, 0x2B02);
    let use_cuda_joint = !samples.is_empty()
        && crate::cuda_backend::cuda_microbatch_enabled()
        && crate::cuda_backend::global_cuda_engine().is_some_and(|c| c.has_cross_sid_mix_gpu());
    let sa2_steps = ((opts.restarts as usize) * 24).max(72);
    let (sa2_g_res, sa2_s_res) = if use_cuda_joint {
        let mut res2 = joint_multi_chip_sa_lockstep_cuda(
            &[(greedy_2v, sa2_seed_g), (spec_2v, sa2_seed_s)],
            sa2_steps,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        );
        let s_res = res2.pop().unwrap();
        let g_res = res2.pop().unwrap();
        (g_res, s_res)
    } else if use_par {
        rayon::join(
            || {
                joint_multi_chip_sa(
                    greedy_2v,
                    sa2_seed_g,
                    sa2_steps,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            },
            || {
                joint_multi_chip_sa(
                    spec_2v,
                    sa2_seed_s,
                    sa2_steps,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            },
        )
    } else {
        (
            joint_multi_chip_sa(
                greedy_2v,
                sa2_seed_g,
                sa2_steps,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                aa_decim,
            ),
            joint_multi_chip_sa(
                spec_2v,
                sa2_seed_s,
                sa2_steps,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                aa_decim,
            ),
        )
    };
    let (best_sa2_loss, best_sa2_layers) = if sa2_s_res.0 < sa2_g_res.0 {
        sa2_s_res
    } else {
        sa2_g_res
    };
    let (pol2_loss, pol2_layers) = polish_joint_layers_vol_cutoff_res(
        best_sa2_layers,
        best_sa2_loss,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
        SUBSTAGE_CROSS_2V,
    );
    let eval_2v_canon = |layers: &[CrossSidLayerSpec; 2]| -> f32 {
        let l_args = [
            (&layers[0].genome, active_filter_opt(&layers[0].filter), layers[0].detune_cents, layers[0].vol),
            (&layers[1].genome, active_filter_opt(&layers[1].filter), layers[1].detune_cents, layers[1].vol),
        ];
        eval_cross_sid_layers_ms_ex(&l_args, samples, ref_feats, multispeed, brightness, renderer, final_aa)
    };
    let (mut final_2v, loss_2v) = if final_aa && !aa_decim {
        let l_g = eval_2v_canon(&greedy_2v);
        let l_p = eval_2v_canon(&pol2_layers);
        if l_g <= l_p { (greedy_2v, l_g) } else { (pol2_layers, l_p) }
    } else if greedy_2v_loss < pol2_loss {
        (greedy_2v, greedy_2v_loss)
    } else {
        (pol2_layers, pol2_loss)
    };
    strip_ringmod_sync_bits(&mut final_2v[1].genome);
    let loss_2v_final = if final_2v[1].genome != pol2_layers[1].genome && final_2v[1].genome != greedy_2v[1].genome {
        eval_2v_canon(&final_2v)
    } else {
        loss_2v
    };
    let (g1_2v, f1_2v, d1_2v, v1_2v) = (
        final_2v[0].genome,
        final_2v[0].filter,
        final_2v[0].detune_cents,
        final_2v[0].vol,
    );
    let (g2_2v, f2_2v, d2_2v, v2_2v) = (
        final_2v[1].genome,
        final_2v[1].filter,
        final_2v[1].detune_cents,
        final_2v[1].vol,
    );

    if loss_2v_final.is_finite() && loss_2v_final < canonical_1v_loss {
        res.has_cross_2v = 1;
        res.cross_2v_loss = loss_2v_final;
        res.cross_2v_genomes = [g1_2v, g2_2v];
        res.cross_2v_filters = [f1_2v, f2_2v];
        res.cross_2v_detune_cents = [d1_2v, d2_2v];
        res.cross_2v_layer_vol = [v1_2v, v2_2v];
    }

    if opts.target_loss > 0.0 && loss_2v_final.is_finite() && loss_2v_final <= opts.target_loss {
        return res;
    }

    // --- Stage C: Multi-Seed Layer 3 Screening + Compass Blue-Island Targeting + Joint 3-Chip SA ---
    report_subprogress(SUBSTAGE_CROSS_3V, 5, 1, 1, loss_2v_final.min(canonical_1v_loss));
    let feats_2v_post = render_mix_feats(&final_2v, samples, ref_feats, renderer, aa_decim);
    let compass_2v = compute_tonal_diff_compass(ref_feats, &feats_2v_post, renderer.is_6581);
    let blue_3v_seeds = build_blue_island_layer_seeds(&compass_2v, &g1_2v, multispeed);
    let sf2_peak_3v_seeds = build_sf2_inharmonic_peak_seeds(
        samples,
        ref_feats,
        &feats_2v_post,
        &g1_2v,
        multispeed,
        renderer.sr,
        renderer.is_6581,
    );
    let mut lib_3v = library.clone();
    lib_3v.extend(blue_3v_seeds.iter().cloned());
    lib_3v.extend(sf2_peak_3v_seeds.iter().cloned());

    let prep_2v_fixed = |base_2v: [CrossSidLayerSpec; 2]| {
        let [l1_2, l2_2] = base_2v;
        let (y1_2, ep1_2, rp1_2) =
            render_layer_wavs_with_peak(&l1_2.genome, &l1_2.filter, l1_2.detune_cents, samples, ref_feats, renderer, aa_decim);
        let (y2_2, ep2_2, rp2_2) =
            render_layer_wavs_with_peak(&l2_2.genome, &l2_2.filter, l2_2.detune_cents, samples, ref_feats, renderer, aa_decim);
        let (fixed_12, peaks_12, raw_peaks_12, gain_12) =
            sum_two_weighted_layer_wavs(&y1_2, &ep1_2, &rp1_2, l1_2.vol, &y2_2, &ep2_2, &rp2_2, l2_2.vol);
        (y2_2, ep2_2, rp2_2, fixed_12, peaks_12, raw_peaks_12, gain_12)
    };

    let finish_greedy_3v_seed = |base_2v: [CrossSidLayerSpec; 2],
                                 y2_2: &[Vec<f32>],
                                 ep2_2: &[f32],
                                 rp2_2: &[f32],
                                 g3_3v_g: SidGenome,
                                 f3_3v_g: FilterSpec,
                                 d3_3v_g: f32,
                                 v3_3v_g: u8|
     -> (f32, [CrossSidLayerSpec; 3]) {
        let [l1_2, l2_2] = base_2v;
        let (y3_c, ep3_c, rp3_c) =
            render_layer_wavs_with_peak(&g3_3v_g, &f3_3v_g, d3_3v_g, samples, ref_feats, renderer, aa_decim);
        let (fixed_23, peaks_23, raw_peaks_23, gain_23) =
            sum_two_weighted_layer_wavs(y2_2, ep2_2, rp2_2, l2_2.vol, &y3_c, &ep3_c, &rp3_c, v3_3v_g);
        let init_c1_loss = eval_layer_against_fixed(
            &l1_2.genome,
            &l1_2.filter,
            l1_2.detune_cents,
            l1_2.vol,
            &fixed_23,
            &peaks_23,
            &raw_peaks_23,
            gain_23,
            None,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            false,
        );
        let (loss_c1, g1_3v_g, f1_3v_g, d1_3v_g, v1_3v_g) = polish_cross_sid_layer(
            l1_2.genome,
            l1_2.filter,
            l1_2.detune_cents,
            l1_2.vol,
            init_c1_loss,
            &fixed_23,
            &peaks_23,
            &raw_peaks_23,
            gain_23,
            None,
            true,
            false,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );

        let (y1_3v_g, ep1_3v_g, rp1_3v_g) =
            render_layer_wavs_with_peak(&g1_3v_g, &f1_3v_g, d1_3v_g, samples, ref_feats, renderer, aa_decim);
        let (fixed_13, peaks_13, raw_peaks_13, gain_13) =
            sum_two_weighted_layer_wavs(&y1_3v_g, &ep1_3v_g, &rp1_3v_g, v1_3v_g, &y3_c, &ep3_c, &rp3_c, v3_3v_g);
        let (loss_c2, mut g2_3v_g, f2_3v_g, d2_3v_g, v2_3v_g) = polish_cross_sid_layer(
            l2_2.genome,
            l2_2.filter,
            l2_2.detune_cents,
            l2_2.vol,
            loss_c1,
            &fixed_13,
            &peaks_13,
            &raw_peaks_13,
            gain_13,
            Some(&g1_3v_g),
            false,
            true,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        );
        strip_ringmod_sync_bits(&mut g2_3v_g);

        let (g3_loss, pg3, pf3, pd3, pv3) = if init_c1_loss - loss_c2 > 0.005 {
            let (y2_3v_g, ep2_3v_g, rp2_3v_g) =
                render_layer_wavs_with_peak(&g2_3v_g, &f2_3v_g, d2_3v_g, samples, ref_feats, renderer, aa_decim);
            let (fixed_12, peaks_12, raw_peaks_12, gain_12) =
                sum_two_weighted_layer_wavs(&y1_3v_g, &ep1_3v_g, &rp1_3v_g, v1_3v_g, &y2_3v_g, &ep2_3v_g, &rp2_3v_g, v2_3v_g);
            polish_cross_sid_layer(
                g3_3v_g,
                f3_3v_g,
                d3_3v_g,
                v3_3v_g,
                loss_c2,
                &fixed_12,
                &peaks_12,
                &raw_peaks_12,
                gain_12,
                Some(&g1_3v_g),
                false,
                true,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
            )
        } else {
            (loss_c2, g3_3v_g, f3_3v_g, d3_3v_g, v3_3v_g)
        };
        let mut g3_out = pg3;
        strip_ringmod_sync_bits(&mut g3_out);
        (
            g3_loss,
            [
                CrossSidLayerSpec {
                    genome: g1_3v_g,
                    filter: f1_3v_g,
                    detune_cents: d1_3v_g,
                    vol: v1_3v_g,
                },
                CrossSidLayerSpec {
                    genome: g2_3v_g,
                    filter: f2_3v_g,
                    detune_cents: d2_3v_g,
                    vol: v2_3v_g,
                },
                CrossSidLayerSpec {
                    genome: g3_out,
                    filter: pf3,
                    detune_cents: pd3,
                    vol: pv3,
                },
            ],
        )
    };

    let two_v_differs = greedy_2v[0].genome != final_2v[0].genome
        || greedy_2v[0].filter != final_2v[0].filter
        || greedy_2v[0].vol != final_2v[0].vol
        || greedy_2v[1].genome != final_2v[1].genome
        || greedy_2v[1].filter != final_2v[1].filter
        || (greedy_2v[1].detune_cents - final_2v[1].detune_cents).abs() > 1e-3
        || greedy_2v[1].vol != final_2v[1].vol;

    let (y2_post, ep2_post, rp2_post, fixed_12_post, peaks_12_post, raw_peaks_12_post, gain_12_post) =
        prep_2v_fixed(final_2v);
    let pre_2v_opt = if two_v_differs { Some(prep_2v_fixed(greedy_2v)) } else { None };

    let mut stage_c_anchors = Vec::with_capacity(2);
    stage_c_anchors.push((
        fixed_12_post.as_slice(),
        peaks_12_post.as_slice(),
        raw_peaks_12_post.as_slice(),
        gain_12_post,
        &final_2v[0].genome,
        lib_3v.len(),
        Some((SUBSTAGE_CROSS_3V, 6, 11)),
    ));
    if let Some((_, _, _, ref f12, ref p12, ref rp12, g12)) = pre_2v_opt {
        stage_c_anchors.push((
            f12.as_slice(),
            p12.as_slice(),
            rp12.as_slice(),
            g12,
            &greedy_2v[0].genome,
            lib_3v.len(),
            Some((SUBSTAGE_CROSS_3V, 12, 15)),
        ));
    }

    let stage_c_screened: Vec<(f32, SidGenome, FilterSpec, f32, u8)> =
        if let Some(stft_res) = try_screen_cross_sid_anchors_stft(
            &lib_3v,
            &stage_c_anchors,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            opts,
        ) {
            stft_res
        } else {
            let mut v = Vec::with_capacity(stage_c_anchors.len());
            v.push(screen_and_polish_cross_sid_layer(
                &lib_3v,
                &fixed_12_post,
                &peaks_12_post,
                &raw_peaks_12_post,
                gain_12_post,
                &final_2v[0].genome,
                samples,
                ref_feats,
                multispeed,
                brightness,
                renderer,
                opts,
                Some((SUBSTAGE_CROSS_3V, 6, 11)),
            ));
            if let Some((_, _, _, ref f12, ref p12, ref rp12, g12)) = pre_2v_opt {
                v.push(screen_and_polish_cross_sid_layer(
                    &lib_3v,
                    f12,
                    p12,
                    rp12,
                    g12,
                    &greedy_2v[0].genome,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    opts,
                    Some((SUBSTAGE_CROSS_3V, 12, 15)),
                ));
            }
            v
        };

    let (_, g3_post, f3_post, d3_post, v3_post) = stage_c_screened[0];
    let (greedy_post_loss, greedy_post_3v) = finish_greedy_3v_seed(
        final_2v,
        &y2_post,
        &ep2_post,
        &rp2_post,
        g3_post,
        f3_post,
        d3_post,
        v3_post,
    );
    let mut greedy_best_loss = greedy_post_loss;
    let mut greedy_best_3v = greedy_post_3v;

    let mut stage_c_seeds: Vec<([CrossSidLayerSpec; 3], u64)> = vec![
        (greedy_post_3v, cross_sid_seed_hash(base_g1, samples, 0x3A01)),
    ];
    if let (true, Some((ref y2_pre, ref ep2_pre, ref rp2_pre, _, _, _, _))) = (two_v_differs, pre_2v_opt) {
        let (_, g3_pre, f3_pre, d3_pre, v3_pre) = stage_c_screened[1];
        let (greedy_pre_loss, greedy_pre_3v) =
            finish_greedy_3v_seed(greedy_2v, y2_pre, ep2_pre, rp2_pre, g3_pre, f3_pre, d3_pre, v3_pre);
        if greedy_pre_loss < greedy_best_loss {
            greedy_best_loss = greedy_pre_loss;
            greedy_best_3v = greedy_pre_3v;
        }
        stage_c_seeds.push((greedy_pre_3v, cross_sid_seed_hash(base_g1, samples, 0x3C03)));
    }
    report_subprogress(SUBSTAGE_CROSS_3V, 16, 1, 1, greedy_best_loss);
    let (_spec_3v_loss, spec_3v) = build_analytical_3band_seed(
        base_g1,
        base_f1,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        aa_decim,
        use_par,
    );
    report_subprogress(SUBSTAGE_CROSS_3V, 18, 1, 1, greedy_best_loss.min(_spec_3v_loss));
    stage_c_seeds.push((spec_3v, cross_sid_seed_hash(base_g1, samples, 0x3B02)));
    if opts.enable_greenfield != 0 {
        let gf_3v_seeds = super::greenfield_2v::build_greenfield_cross3v_beam_seeds_ex(
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            extra_1v_seeds,
        );
        for (gf_idx, gf_seed) in gf_3v_seeds.into_iter().enumerate() {
            stage_c_seeds.push((
                gf_seed,
                cross_sid_seed_hash(base_g1, samples, 0x3D10 + gf_idx as u64),
            ));
        }
    }
    let take_3v = (opts.restarts as usize / 2).max(4);
    for (m_idx, &(eg1, ef1, eg2, ef2, eg3, ef3, ev2, ev3)) in extra_3v_seeds.iter().take(take_3v).enumerate() {
        stage_c_seeds.push((
            [
                CrossSidLayerSpec {
                    genome: eg1,
                    filter: ef1,
                    detune_cents: 0.0,
                    vol: 15,
                },
                CrossSidLayerSpec {
                    genome: eg2,
                    filter: ef2,
                    detune_cents: 0.0,
                    vol: ev2.clamp(1, 15),
                },
                CrossSidLayerSpec {
                    genome: eg3,
                    filter: ef3,
                    detune_cents: 0.0,
                    vol: ev3.clamp(1, 15),
                },
            ],
            cross_sid_seed_hash(base_g1, samples, 0x3E10 + m_idx as u64),
        ));
    }
    if let Some(blue_grp) = blue_3v_seeds.first() {
        let blue_f = blue_grp
            .filters
            .first()
            .copied()
            .unwrap_or_else(|| make_cross_filter(0xA0, compass_2v.blue_island_cutoff, 6));
        let blue_spec = CrossSidLayerSpec {
            genome: blue_grp.genome,
            filter: blue_f,
            detune_cents: blue_grp.detune_cents,
            vol: 6,
        };
        stage_c_seeds.push((
            [final_2v[0], final_2v[1], blue_spec],
            cross_sid_seed_hash(base_g1, samples, 0x3D04),
        ));
    }

    // --- Cross-SID v3: Joint 3-Chip SA across all Stage-C seeds ---
    let sa3_steps = ((opts.restarts as usize) * 32).max(96);
    let sa3_results: Vec<(f32, [CrossSidLayerSpec; 3])> = if use_cuda_joint {
        joint_multi_chip_sa_lockstep_cuda(
            &stage_c_seeds,
            sa3_steps,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            aa_decim,
            use_par,
        )
    } else if use_par {
        stage_c_seeds
            .par_iter()
            .map(|&(seed_layers, rng_seed)| {
                joint_multi_chip_sa(
                    seed_layers,
                    rng_seed,
                    sa3_steps,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            })
            .collect()
    } else {
        stage_c_seeds
            .iter()
            .map(|&(seed_layers, rng_seed)| {
                joint_multi_chip_sa(
                    seed_layers,
                    rng_seed,
                    sa3_steps,
                    samples,
                    ref_feats,
                    multispeed,
                    brightness,
                    renderer,
                    aa_decim,
                )
            })
            .collect()
    };
    let mut best_sa3_loss = f32::INFINITY;
    let mut best_sa3_layers = greedy_best_3v;
    for (sl, slayers) in sa3_results {
        if sl < best_sa3_loss {
            best_sa3_loss = sl;
            best_sa3_layers = slayers;
        }
    }
    let (pol3_loss, pol3_layers) = polish_joint_layers_vol_cutoff_res(
        best_sa3_layers,
        best_sa3_loss,
        samples,
        ref_feats,
        multispeed,
        brightness,
        renderer,
        opts,
        SUBSTAGE_CROSS_3V,
    );
    let eval_3v_canon = |layers: &[CrossSidLayerSpec; 3]| -> f32 {
        let l_args = [
            (&layers[0].genome, active_filter_opt(&layers[0].filter), layers[0].detune_cents, layers[0].vol),
            (&layers[1].genome, active_filter_opt(&layers[1].filter), layers[1].detune_cents, layers[1].vol),
            (&layers[2].genome, active_filter_opt(&layers[2].filter), layers[2].detune_cents, layers[2].vol),
        ];
        eval_cross_sid_layers_ms_ex(&l_args, samples, ref_feats, multispeed, brightness, renderer, final_aa)
    };
    let (mut final_3v, loss_3v) = if final_aa && !aa_decim {
        let l_g = eval_3v_canon(&greedy_best_3v);
        let l_p = eval_3v_canon(&pol3_layers);
        if l_g <= l_p { (greedy_best_3v, l_g) } else { (pol3_layers, l_p) }
    } else if greedy_best_loss < pol3_loss {
        (greedy_best_3v, greedy_best_loss)
    } else {
        (pol3_layers, pol3_loss)
    };
    let orig_l2 = final_3v[1].genome;
    let orig_l3 = final_3v[2].genome;
    strip_ringmod_sync_bits(&mut final_3v[1].genome);
    strip_ringmod_sync_bits(&mut final_3v[2].genome);
    let loss_3v_final = if final_3v[1].genome != orig_l2 || final_3v[2].genome != orig_l3 {
        eval_3v_canon(&final_3v)
    } else {
        loss_3v
    };
    let [l1_f, l2_f, l3_f] = final_3v;

    if loss_3v_final.is_finite() && loss_3v_final < loss_2v_final.min(canonical_1v_loss) {
        res.has_cross_3v = 1;
        res.cross_3v_loss = loss_3v_final;
        res.cross_3v_genomes = [l1_f.genome, l2_f.genome, l3_f.genome];
        res.cross_3v_filters = [l1_f.filter, l2_f.filter, l3_f.filter];
        res.cross_3v_detune_cents = [l1_f.detune_cents, l2_f.detune_cents, l3_f.detune_cents];
        res.cross_3v_layer_vol = [l1_f.vol, l2_f.vol, l3_f.vol];
    }

    res
}

/// Optimizes `CrossSid4v` (2 SIDs, Layer 0 = RingMod/Sync 2V + Layer 1 = 1V with independent
/// filter and `$D418` volume) and `CrossSid6v` (3 SIDs, adding Layer 2 = 1V).
#[allow(clippy::too_many_arguments)]
pub fn refine_cross_sid_mod_variants_ex(
    cross: &CrossSidVariantsResult,
    base_1v_loss: f32,
    rm_2v_g: &SidGenome,
    rm_2v_f: &FilterSpec,
    rm_2v_loss: f32,
    samples: &[NoteSample],
    ref_feats: &[AudioFeatures],
    multispeed: i32,
    brightness: f32,
    renderer: &FastGt2SidRenderer,
    opts: &SearchOptions,
) -> CrossSidVariantsResult {
    let mut out = CrossSidVariantsResult::default();
    if samples.is_empty()
        || samples.len() != ref_feats.len()
        || !super::variants::genome_has_mod_bits(rm_2v_g)
    {
        return out;
    }

    let ms = multispeed.max(0);
    let final_aa = renderer.sr >= 44100 && opts.enable_aa_decimation != 0;
    let dry_f = FilterSpec::default();
    let base_pt = if rm_2v_g.pt_init != 0 { rm_2v_g.pt_init } else { 0x0580 };

    let eval_layers = |layers: &[CrossSidLayerSpec]| -> f32 {
        let l_args: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> = layers
            .iter()
            .map(|l| (&l.genome, active_filter_opt(&l.filter), l.detune_cents, l.vol))
            .collect();
        eval_cross_sid_layers_ms_ex(
            &l_args,
            samples,
            ref_feats,
            multispeed,
            brightness,
            renderer,
            final_aa,
        )
    };

    let make_clean_layer = |w: u8, wt_n: u8, ad: u8, sr_b: u8, det: f32, f: FilterSpec| -> CrossSidLayerSpec {
        let mut g = make_clean_cross_genome_synced(ad, sr_b, rm_2v_g.gatetimer, base_pt, w, wt_n, ms, rm_2v_g);
        strip_ringmod_sync_bits(&mut g);
        CrossSidLayerSpec {
            genome: g,
            filter: f,
            detune_cents: det,
            vol: 15,
        }
    };

    let mut cand_pool: Vec<CrossSidLayerSpec> = Vec::with_capacity(14);
    let mut push_cand = |mut spec: CrossSidLayerSpec| {
        strip_ringmod_sync_bits(&mut spec.genome);
        if !cand_pool.iter().any(|c| {
            c.genome == spec.genome
                && c.filter == spec.filter
                && (c.detune_cents - spec.detune_cents).abs() < 1e-3
        }) {
            cand_pool.push(spec);
        }
    };

    if cross.has_cross_2v != 0 {
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_2v_genomes[1],
            filter: cross.cross_2v_filters[1],
            detune_cents: cross.cross_2v_detune_cents[1],
            vol: cross.cross_2v_layer_vol[1].max(1),
        });
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_2v_genomes[0],
            filter: cross.cross_2v_filters[0],
            detune_cents: cross.cross_2v_detune_cents[0],
            vol: cross.cross_2v_layer_vol[0].max(1),
        });
    }
    if cross.has_cross_3v != 0 {
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_3v_genomes[1],
            filter: cross.cross_3v_filters[1],
            detune_cents: cross.cross_3v_detune_cents[1],
            vol: cross.cross_3v_layer_vol[1].max(1),
        });
        push_cand(CrossSidLayerSpec {
            genome: cross.cross_3v_genomes[2],
            filter: cross.cross_3v_filters[2],
            detune_cents: cross.cross_3v_detune_cents[2],
            vol: cross.cross_3v_layer_vol[2].max(1),
        });
    }

    let (eff_ad, eff_sr) = effective_adsr(rm_2v_g);
    let lp_warm = make_cross_filter(0x90, 0x48, 2);
    let (min_mod_p, max_mod_p) = sample_pitch_bounds(samples);
    let mut push_checked = |spec: CrossSidLayerSpec| {
        if layer_pitch_in_gt2_range(min_mod_p, max_mod_p, spec.detune_cents, &spec.genome) {
            push_cand(spec);
        }
    };
    // Clean low/fundamental & sub-octave anchors (bounded to GT2 playable MIDI [12..107]) + harmonic/noise accents
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, 0.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -1200.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -2400.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -3600.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x00, eff_ad, eff_sr, -4800.0, dry_f));
    push_checked(make_clean_layer(0x11, 0x0C, eff_ad, eff_sr, 0.0, dry_f));
    push_checked(make_clean_layer(0x41, 0x00, eff_ad, eff_sr, 0.0, lp_warm));
    push_checked(make_clean_layer(0x41, 0x00, eff_ad, eff_sr, -1200.0, lp_warm));
    push_cand(make_clean_layer(0x81, 0x80 | 58, 0x03, 0x03, 0.0, dry_f));

    // Also include signal-driven SF2 peak / sub-fundamental seeds relative to rm_2v_g's output
    let rm_feats: Vec<AudioFeatures> = samples
        .iter()
        .map(|s| {
            let (mix, ep, raw_peak) = eval::render_cross_sid_mix_with_peak(
                &[(rm_2v_g, active_filter_opt(rm_2v_f), 0.0, 15)],
                s,
                renderer,
                final_aa,
            );
            compute_audio_features_with_peak(
                &mix,
                renderer.sr,
                s.midi_pitch,
                Some(s.gate_sec as f64),
                ep,
                Some(raw_peak),
                RESID_PATCH_FLAG_IS_REF,
            )
        })
        .collect();
    for cg in build_sf2_inharmonic_peak_seeds(
        samples,
        ref_feats,
        &rm_feats,
        rm_2v_g,
        multispeed,
        renderer.sr,
        renderer.is_6581,
    ) {
        if let Some(f0) = cg.filters.first().copied() {
            push_cand(CrossSidLayerSpec {
                genome: cg.genome,
                filter: f0,
                detune_cents: cg.detune_cents,
                vol: 15,
            });
        }
    }

    let rm_l0 = CrossSidLayerSpec {
        genome: *rm_2v_g,
        filter: *rm_2v_f,
        detune_cents: 0.0,
        vol: 15,
    };

    let dyns: Vec<f32> = samples.iter().map(|s| s.velocity_dyn).collect();
    let exact_sec = uniform_exact_total_sec(samples, ref_feats);
    let use_par = should_use_rayon(opts.max_inner_threads);
    let has_cs_cuda = crate::cuda_backend::global_cuda_engine()
        .is_some_and(|c| c.has_cross_sid_mix_gpu() && c.has_gpu_loss_eval());

    let scale_fixed_single = |wavs: &[Vec<f32>],
                              peaks: &[f32],
                              raw_peaks: &[f32],
                              vol: u8|
     -> (Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32) {
        let g = layer_vol_to_gain(vol);
        let sw: Vec<Vec<f32>> = wavs
            .iter()
            .map(|w| w.iter().map(|&x| x * g).collect())
            .collect();
        let srp: Vec<f32> = raw_peaks
            .iter()
            .map(|&rp| if rp > 1.0 { rp * g } else { 0.0 })
            .collect();
        (sw, peaks.to_vec(), srp, g)
    };

    let build_layer_jobs = |layer_list: &[CrossSidLayerSpec]| -> Vec<crate::cuda_backend::GpuNoteJob> {
        let mut jobs = Vec::with_capacity(layer_list.len() * samples.len());
        for l in layer_list {
            let f_opt = active_filter_opt(&l.filter);
            for s in samples {
                let vf = renderer.build_voice_frames_ex(
                    &l.genome,
                    s.midi_pitch,
                    s.gate_sec as f64,
                    s.velocity_dyn as f64,
                    1,
                    true,
                    None,
                    exact_sec,
                    l.detune_cents,
                );
                jobs.push(build_gpu_note_job_with_filter(&vf, &l.genome, f_opt, renderer, true, s.midi_pitch));
            }
        }
        jobs
    };

    // Keep exact CPU parity on the top-3 GPU candidates (immune to 1-ULP ties or ringmod drift).
    let verify_top3_4v = |losses: &[f32], pairs: &[[CrossSidLayerSpec; 2]]| -> Option<(f32, [CrossSidLayerSpec; 2])> {
        let mut idxs: Vec<usize> = (0..losses.len()).filter(|&i| losses[i].is_finite()).collect();
        idxs.sort_by(|&a, &b| losses[a].total_cmp(&losses[b]));
        let mut best: Option<(f32, [CrossSidLayerSpec; 2])> = None;
        for idx in idxs.into_iter().take(3) {
            let pair = pairs[idx];
            let lv = eval_layers(&pair);
            if lv.is_finite() && best.as_ref().map_or(true, |b| lv < b.0) {
                best = Some((lv, pair));
            }
        }
        best
    };

    // --- 1. CrossSid4v (2 SIDs: RingMod/Sync 2V + 1V with independent filter & $D418 volume) ---
    let mut best_4v: Option<(f32, [CrossSidLayerSpec; 2])> = None;
    let v_pairs_4v = [(15u8, 15u8), (10, 15), (6, 15), (15, 10), (15, 6)];
    let mut ran_4v_gpu = false;
    if has_cs_cuda && !cand_pool.is_empty() {
        let (rm_wavs, rm_peaks, rm_raws) = render_layer_wavs_with_peak(
            &rm_l0.genome, &rm_l0.filter, rm_l0.detune_cents, samples, ref_feats, renderer, final_aa,
        );
        let v0_levels = [15u8, 10u8, 6u8];
        let fg_owned: Vec<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32)> = v0_levels
            .iter()
            .map(|&v0| scale_fixed_single(&rm_wavs, &rm_peaks, &rm_raws, v0))
            .collect();
        let fg_refs: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = fg_owned
            .iter()
            .map(|t| (t.0.as_slice(), t.1.as_slice(), t.2.as_slice(), t.3))
            .collect();
        let layer_jobs = build_layer_jobs(&cand_pool);
        let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> =
            Vec::with_capacity(cand_pool.len() * v_pairs_4v.len());
        let mut pairs_4v: Vec<[CrossSidLayerSpec; 2]> =
            Vec::with_capacity(cand_pool.len() * v_pairs_4v.len());
        for (ci, c1) in cand_pool.iter().enumerate() {
            for &(v0, v1) in &v_pairs_4v {
                let fg_idx = match v0 { 15 => 0, 10 => 1, _ => 2 };
                let mut l0 = rm_l0;
                let mut l1 = *c1;
                l0.vol = v0;
                l1.vol = v1;
                mix_cands.push((ci, fg_idx, v1, &rm_l0.genome));
                pairs_4v.push([l0, l1]);
            }
        }
        let _ts = CrossSidTraceScope::enter("cs46_4v_sweep");
        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
            &layer_jobs, &fg_refs, &mix_cands, samples, ref_feats, &dyns,
            multispeed, brightness, renderer, final_aa, use_par, false,
        ) {
            ran_4v_gpu = true;
            best_4v = verify_top3_4v(&losses, &pairs_4v);
        }
    }
    if !ran_4v_gpu {
        for c1 in &cand_pool {
            for &(v0, v1) in &v_pairs_4v {
                let mut l0 = rm_l0;
                let mut l1 = *c1;
                l0.vol = v0;
                l1.vol = v1;
                let lv = eval_layers(&[l0, l1]);
                if lv.is_finite() && best_4v.as_ref().map_or(true, |b| lv < b.0) {
                    best_4v = Some((lv, [l0, l1]));
                }
            }
        }
    }

    // Also test clean narrowband Triangle-RingMod (0x15) on Layer 0 against top cand_pool anchors,
    // so broadband Hard-Sync seeds never block narrowband bell partial pairs.
    let hp_rm = make_cross_filter(0xC0, 0x58, 8);
    let top_c1_count = cand_pool.len().min(6);
    let mut tri_l0_list: Vec<CrossSidLayerSpec> = Vec::with_capacity(24);
    for &wt_n in &[0x00u8, 0x0Cu8, 0x18u8] {
        for &ratio in &[1.414f32, 1.5, 2.0, 2.756] {
            let mut tri_rm = SidGenome::default();
            tri_rm.ad = eff_ad;
            tri_rm.sr = eff_sr;
            tri_rm.gatetimer = rm_2v_g.gatetimer;
            tri_rm.firstwave = 0xFF;
            tri_rm.pt_init = base_pt;
            tri_rm.ring_mod_ratio = ratio;
            set_wt_rows_with_loop(&mut tri_rm, &[(0x15, wt_n)], -1);
            enforce_nohr_noise_invariant(&mut tri_rm, ms);
            clamp_cmd_setsr_invariant(&mut tri_rm);
            for &f0_rm in &[dry_f, hp_rm] {
                tri_l0_list.push(CrossSidLayerSpec { genome: tri_rm, filter: f0_rm, detune_cents: 0.0, vol: 15 });
            }
        }
    }
    let v_pairs_tri = [(10u8, 15u8), (6, 15), (15, 10)];
    let mut ran_tri_gpu = false;
    if has_cs_cuda && top_c1_count > 0 && !tri_l0_list.is_empty() {
        let mut fg_owned: Vec<(Vec<Vec<f32>>, Vec<f32>, Vec<f32>, f32)> =
            Vec::with_capacity(top_c1_count * 2);
        for c1 in cand_pool.iter().take(top_c1_count) {
            let (cw, cp, crp) = render_layer_wavs_with_peak(
                &c1.genome, &c1.filter, c1.detune_cents, samples, ref_feats, renderer, final_aa,
            );
            fg_owned.push(scale_fixed_single(&cw, &cp, &crp, 15));
            fg_owned.push(scale_fixed_single(&cw, &cp, &crp, 10));
        }
        let fg_refs: Vec<(&[Vec<f32>], &[f32], &[f32], f32)> = fg_owned
            .iter()
            .map(|t| (t.0.as_slice(), t.1.as_slice(), t.2.as_slice(), t.3))
            .collect();
        let layer_jobs = build_layer_jobs(&tri_l0_list);
        let n_tri = tri_l0_list.len() * top_c1_count * v_pairs_tri.len();
        let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> = Vec::with_capacity(n_tri);
        let mut pairs_tri: Vec<[CrossSidLayerSpec; 2]> = Vec::with_capacity(n_tri);
        for (ti, tri_l0) in tri_l0_list.iter().enumerate() {
            for (ci, c1) in cand_pool.iter().take(top_c1_count).enumerate() {
                for &(v0, v1) in &v_pairs_tri {
                    let fg_idx = ci * 2 + if v1 == 15 { 0 } else { 1 };
                    let mut l0 = *tri_l0;
                    let mut l1 = *c1;
                    l0.vol = v0;
                    l1.vol = v1;
                    // `primary_g1` must be `&tri_l0.genome` (matches `layers[0].0` in `eval_cross_sid_layers_ms_ex`).
                    mix_cands.push((ti, fg_idx, v0, &tri_l0.genome));
                    pairs_tri.push([l0, l1]);
                }
            }
        }
        let _ts = CrossSidTraceScope::enter("cs46_tri_rm_sweep");
        if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
            &layer_jobs, &fg_refs, &mix_cands, samples, ref_feats, &dyns,
            multispeed, brightness, renderer, final_aa, use_par, false,
        ) {
            ran_tri_gpu = true;
            if let Some(tri_best) = verify_top3_4v(&losses, &pairs_tri) {
                if best_4v.as_ref().map_or(true, |b| tri_best.0 < b.0) {
                    best_4v = Some(tri_best);
                }
            }
        }
    }
    if !ran_tri_gpu {
        for tri_l0 in &tri_l0_list {
            for c1 in cand_pool.iter().take(top_c1_count) {
                for &(v0, v1) in &v_pairs_tri {
                    let mut l0 = *tri_l0;
                    let mut l1 = *c1;
                    l0.vol = v0;
                    l1.vol = v1;
                    let lv = eval_layers(&[l0, l1]);
                    if lv.is_finite() && best_4v.as_ref().map_or(true, |b| lv < b.0) {
                        best_4v = Some((lv, [l0, l1]));
                    }
                }
            }
        }
    }

    let polish_cross_mod = |init: &[CrossSidLayerSpec],
                            mut cur_l: f32,
                            n_steps: usize,
                            seed: u64|
     -> (f32, Vec<CrossSidLayerSpec>) {
        let init_l = cur_l;
        let mut rng = SmallRng::seed_from_u64(seed);
        let mut cur = init.to_vec();
        let k_len = cur.len();
        let modes = [0x90u8, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0];
        let n_s = samples.len();
        let mut layer_wavs: Vec<Vec<Vec<f32>>> = Vec::with_capacity(k_len);
        let mut layer_peaks: Vec<Vec<f32>> = Vec::with_capacity(k_len);
        let mut layer_raw_peaks: Vec<Vec<f32>> = Vec::with_capacity(k_len);
        for l in &cur {
            let (w, p, rp) = render_layer_wavs_with_peak(
                &l.genome, &l.filter, l.detune_cents, samples, ref_feats, renderer, final_aa,
            );
            layer_wavs.push(w);
            layer_peaks.push(p);
            layer_raw_peaks.push(rp);
        }
        let eval_cached = |layers: &[CrossSidLayerSpec],
                           lw: &[Vec<Vec<f32>>],
                           lp: &[Vec<f32>],
                           lrp: &[Vec<f32>],
                           override_k: Option<(usize, &[Vec<f32>], &[f32], &[f32])>|
         -> f32 {
            if n_s == 0 || layers.is_empty() {
                return eval_layers(layers);
            }
            eval_joint_layers_slice(
                lw,
                lp,
                lrp,
                layers,
                override_k,
                samples,
                ref_feats,
                &dyns,
                renderer.sr,
                multispeed,
                brightness,
            )
        };
        for _ in 0..n_steps {
            let mut nxt = cur.clone();
            let pick = rng.random_range(0..k_len);
            let act = rng.random_range(0..100);
            if pick == 0 && act >= 60 {
                continue;
            }
            let mut synth_changed = false;
            if act < 25 {
                nxt[pick].vol = (nxt[pick].vol as i32 + rng.random_range(-4..=4)).clamp(2, 15) as u8;
            } else if pick == 0 && act < 40 {
                let delta = rng.random_range(-0.20f32..=0.20f32);
                nxt[0].genome.ring_mod_ratio = (nxt[0].genome.ring_mod_ratio + delta).clamp(0.35, 6.0);
                synth_changed = true;
            } else if act < 60 {
                let f = &mut nxt[pick].filter;
                if f.filt_enabled == 0 {
                    *f = make_cross_filter(
                        modes[rng.random_range(0..modes.len())],
                        rng.random_range(0x18..=0xC8),
                        rng.random_range(1..=11),
                    );
                } else if rng.random_bool(0.15) {
                    *f = dry_f;
                } else {
                    match rng.random_range(0..3) {
                        0 => f.filt_cutoff = (f.filt_cutoff as i32 + rng.random_range(-20..=20)).clamp(0x04, 0xFF) as u8,
                        1 => {
                            let kt = f.filt_res & 0xF0;
                            let r = ((f.filt_res & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                            f.filt_res = kt | r;
                        }
                        _ => f.filt_mode = modes[rng.random_range(0..modes.len())],
                    }
                    crate::shared_opt::sanitize_filter_spec(f);
                }
                synth_changed = true;
            } else if pick > 0 && act < 80 {
                let g = &mut nxt[pick].genome;
                let a = ((g.ad >> 4) as i32 + rng.random_range(-2..=2)).clamp(0, 15) as u8;
                let d = ((g.ad & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let s = (((g.sr >> 4) & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                let r = ((g.sr & 0x0F) as i32 + rng.random_range(-3..=3)).clamp(0, 15) as u8;
                g.ad = (a << 4) | d;
                g.sr = (s << 4) | r;
                enforce_nohr_noise_invariant(g, ms);
                clamp_cmd_setsr_invariant(g);
                strip_ringmod_sync_bits(g);
                synth_changed = true;
            } else if pick > 0 {
                let base_semi = (nxt[pick].detune_cents / 100.0).round() * 100.0;
                let micro = nxt[pick].detune_cents - base_semi;
                nxt[pick].detune_cents = base_semi + (micro + rng.random_range(-5.0f32..=5.0)).clamp(-12.0, 12.0);
                synth_changed = true;
            }
            if !synth_changed {
                if nxt[pick].vol == cur[pick].vol {
                    continue;
                }
                let lv = eval_cached(&nxt, &layer_wavs, &layer_peaks, &layer_raw_peaks, None);
                if lv.is_finite() && lv < cur_l {
                    cur_l = lv;
                    cur = nxt;
                }
            } else {
                let (nw, np, nrp) = render_layer_wavs_with_peak(
                    &nxt[pick].genome,
                    &nxt[pick].filter,
                    nxt[pick].detune_cents,
                    samples,
                    ref_feats,
                    renderer,
                    final_aa,
                );
                let lv = eval_cached(
                    &nxt,
                    &layer_wavs,
                    &layer_peaks,
                    &layer_raw_peaks,
                    Some((pick, &nw, &np, &nrp)),
                );
                if lv.is_finite() && lv < cur_l {
                    cur_l = lv;
                    cur = nxt;
                    layer_wavs[pick] = nw;
                    layer_peaks[pick] = np;
                    layer_raw_peaks[pick] = nrp;
                }
            }
        }
        let exact_l = eval_layers(&cur);
        if exact_l.is_finite() && exact_l <= init_l {
            (exact_l, cur)
        } else {
            (init_l, init.to_vec())
        }
    };

    let cross_2v_cap = if cross.has_cross_2v != 0 && cross.cross_2v_loss.is_finite() {
        cross.cross_2v_loss
    } else {
        f32::INFINITY
    };
    let rm_cap = if rm_2v_loss.is_finite() && rm_2v_loss > 0.0 {
        rm_2v_loss
    } else {
        f32::INFINITY
    };

    let mut best_4v_seed: Option<(f32, [CrossSidLayerSpec; 2])> = None;
    if let Some((init_4v_l, init_4v_layers)) = best_4v {
        let (fin_4v_l, fin_4v_vec) = polish_cross_mod(
            &init_4v_layers,
            init_4v_l,
            36,
            0x4C56_0001 ^ (rm_2v_g.ad as u64),
        );
        let pair = [fin_4v_vec[0], fin_4v_vec[1]];
        best_4v_seed = Some((fin_4v_l, pair));
        if fin_4v_l.is_finite() && fin_4v_l < base_1v_loss.min(rm_cap).min(cross_2v_cap) {
            out.has_cross_2v = 1;
            out.cross_2v_loss = fin_4v_l;
            out.cross_2v_genomes = [pair[0].genome, pair[1].genome];
            out.cross_2v_filters = [pair[0].filter, pair[1].filter];
            out.cross_2v_detune_cents = [pair[0].detune_cents, pair[1].detune_cents];
            out.cross_2v_layer_vol = [pair[0].vol, pair[1].vol];
        }
    }

    // --- 2. CrossSid6v (3 SIDs: best CrossSid4v base + Layer 2 on SID 3) ---
    if let Some((base4_l, base4)) = best_4v_seed {
        let mut best_6v: Option<(f32, [CrossSidLayerSpec; 3])> = None;
        let v2_levels = [15u8, 10u8, 6u8];
        let mut ran_6v_gpu = false;
        if has_cs_cuda && !cand_pool.is_empty() {
            let (w0, p0, rp0) = render_layer_wavs_with_peak(
                &base4[0].genome, &base4[0].filter, base4[0].detune_cents, samples, ref_feats, renderer, final_aa,
            );
            let (w1, p1, rp1) = render_layer_wavs_with_peak(
                &base4[1].genome, &base4[1].filter, base4[1].detune_cents, samples, ref_feats, renderer, final_aa,
            );
            let g0 = layer_vol_to_gain(base4[0].vol);
            let g1 = layer_vol_to_gain(base4[1].vol);
            let fixed_gain_sum = g0 + g1;
            let n_s = samples.len();
            let mut sum_wavs: Vec<Vec<f32>> = Vec::with_capacity(n_s);
            let mut sum_peaks: Vec<f32> = Vec::with_capacity(n_s);
            let mut sum_raws: Vec<f32> = Vec::with_capacity(n_s);
            for si in 0..n_s {
                let n = w0[si].len().min(w1[si].len());
                let mut sw = Vec::with_capacity(n);
                for k in 0..n {
                    sw.push(w0[si][k] * g0 + w1[si][k] * g1);
                }
                sum_wavs.push(sw);
                sum_peaks.push(p0[si].max(p1[si]));
                let r0 = if rp0[si] > 1.0 { rp0[si] * g0 } else { 0.0 };
                let r1 = if rp1[si] > 1.0 { rp1[si] * g1 } else { 0.0 };
                sum_raws.push(r0.max(r1));
            }
            let layer_jobs = build_layer_jobs(&cand_pool);
            let mut mix_cands: Vec<(usize, usize, u8, &SidGenome)> =
                Vec::with_capacity(cand_pool.len() * v2_levels.len());
            let mut triples_6v: Vec<[CrossSidLayerSpec; 3]> =
                Vec::with_capacity(cand_pool.len() * v2_levels.len());
            for (ci, c2) in cand_pool.iter().enumerate() {
                for &v2 in &v2_levels {
                    let mut l2 = *c2;
                    l2.vol = v2;
                    mix_cands.push((ci, 0usize, v2, &base4[0].genome));
                    triples_6v.push([base4[0], base4[1], l2]);
                }
            }
            let _ts = CrossSidTraceScope::enter("cs46_6v_sweep");
            if let Some(losses) = try_eval_cross_sid_mix_batches_cuda(
                &layer_jobs,
                &[(sum_wavs.as_slice(), sum_peaks.as_slice(), sum_raws.as_slice(), fixed_gain_sum)],
                &mix_cands, samples, ref_feats, &dyns,
                multispeed, brightness, renderer, final_aa, use_par, false,
            ) {
                ran_6v_gpu = true;
                let mut idxs: Vec<usize> = (0..losses.len()).filter(|&i| losses[i].is_finite()).collect();
                idxs.sort_by(|&a, &b| losses[a].total_cmp(&losses[b]));
                for idx in idxs.into_iter().take(3) {
                    let triple = triples_6v[idx];
                    let lv = eval_layers(&triple);
                    if lv.is_finite() && best_6v.as_ref().map_or(true, |b| lv < b.0) {
                        best_6v = Some((lv, triple));
                    }
                }
            }
        }
        if !ran_6v_gpu {
            for c2 in &cand_pool {
                for &v2 in &v2_levels {
                    let mut l2 = *c2;
                    l2.vol = v2;
                    let lv = eval_layers(&[base4[0], base4[1], l2]);
                    if lv.is_finite() && best_6v.as_ref().map_or(true, |b| lv < b.0) {
                        best_6v = Some((lv, [base4[0], base4[1], l2]));
                    }
                }
            }
        }
        if let Some((init_6v_l, init_6v_layers)) = best_6v {
            let (fin_6v_l, fin_6v_vec) = polish_cross_mod(
                &init_6v_layers,
                init_6v_l,
                36,
                0x6C56_0002 ^ (rm_2v_g.ad as u64),
            );
            let cross_3v_cap = if cross.has_cross_3v != 0 && cross.cross_3v_loss.is_finite() {
                cross.cross_3v_loss
            } else {
                f32::INFINITY
            };
            if fin_6v_l.is_finite() && fin_6v_l < base4_l.min(cross_3v_cap).min(base_1v_loss).min(rm_cap) {
                out.has_cross_3v = 1;
                out.cross_3v_loss = fin_6v_l;
                out.cross_3v_genomes = [fin_6v_vec[0].genome, fin_6v_vec[1].genome, fin_6v_vec[2].genome];
                out.cross_3v_filters = [fin_6v_vec[0].filter, fin_6v_vec[1].filter, fin_6v_vec[2].filter];
                out.cross_3v_detune_cents = [
                    fin_6v_vec[0].detune_cents,
                    fin_6v_vec[1].detune_cents,
                    fin_6v_vec[2].detune_cents,
                ];
                out.cross_3v_layer_vol = [fin_6v_vec[0].vol, fin_6v_vec[1].vol, fin_6v_vec[2].vol];
            }
        }
    }

    out
}

#[allow(clippy::too_many_arguments)]
fn rescore_cross_sid_48k_volumes(
    res: &mut CrossSidVariantsResult,
    base_g1: &SidGenome,
    f1: &FilterSpec,
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
) {
    let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
    let aa_full = search_opts.enable_aa_decimation != 0;
    let use_par_full = should_use_rayon(search_opts.max_inner_threads);
    let base_1v_full = eval_single_genome_ms_ex_with_fine_am(
        base_g1,
        samp_slice,
        ref_feats_full,
        active_filter_opt(f1),
        1,
        multispeed,
        brightness,
        &renderer_full,
        aa_full,
        false,
    );
    if res.has_cross_2v != 0 {
        let cur_v1 = res.cross_2v_layer_vol[1].clamp(1, 15);
        let mut cand_v1s = Vec::with_capacity(5);
        for v in [
            cur_v1,
            (cur_v1 as i32 - 3).clamp(1, 15) as u8,
            (cur_v1 as i32 + 3).clamp(1, 15) as u8,
            15u8,
            8u8,
        ] {
            if !cand_v1s.contains(&v) {
                cand_v1s.push(v);
            }
        }
        let tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> = cand_v1s
            .iter()
            .map(|&v1| {
                (
                    vec![
                        (
                            &res.cross_2v_genomes[0],
                            active_filter_opt(&res.cross_2v_filters[0]),
                            res.cross_2v_detune_cents[0],
                            res.cross_2v_layer_vol[0],
                        ),
                        (
                            &res.cross_2v_genomes[1],
                            active_filter_opt(&res.cross_2v_filters[1]),
                            res.cross_2v_detune_cents[1],
                            v1,
                        ),
                    ],
                    1,
                )
            })
            .collect();
        let losses2 = eval_cross_sid_tiers_batch_ms_ex(
            &tier_specs,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer_full,
            aa_full,
            use_par_full,
        );
        let mut best_l2 = f32::INFINITY;
        let mut best_v1 = cur_v1;
        for (&v1, l) in cand_v1s.iter().zip(losses2.into_iter()) {
            if l.is_finite() && l >= 0.0 && l < best_l2 {
                best_l2 = l;
                best_v1 = v1;
            }
        }
        res.cross_2v_loss = best_l2;
        res.cross_2v_layer_vol[1] = best_v1;
        if res.cross_2v_loss >= base_1v_full {
            res.has_cross_2v = 0;
            res.cross_2v_loss = base_1v_full;
        }
    } else {
        res.cross_2v_loss = base_1v_full;
    }

    let best_pre3_full = base_1v_full.min(res.cross_2v_loss);
    if res.has_cross_3v != 0 {
        let cur_v1 = res.cross_3v_layer_vol[1].clamp(1, 15);
        let cur_v2 = res.cross_3v_layer_vol[2].clamp(1, 15);
        let mut vol_pairs: Vec<(u8, u8)> = Vec::with_capacity(9);
        for v2 in [
            cur_v2,
            (cur_v2 as i32 - 3).clamp(1, 15) as u8,
            (cur_v2 as i32 + 3).clamp(1, 15) as u8,
            15u8,
            8u8,
        ] {
            if !vol_pairs.contains(&(cur_v1, v2)) {
                vol_pairs.push((cur_v1, v2));
            }
        }
        for v1 in [
            (cur_v1 as i32 - 3).clamp(1, 15) as u8,
            (cur_v1 as i32 + 3).clamp(1, 15) as u8,
            15u8,
            8u8,
        ] {
            if !vol_pairs.contains(&(v1, cur_v2)) {
                vol_pairs.push((v1, cur_v2));
            }
        }
        let tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> = vol_pairs
            .iter()
            .map(|&(v1, v2)| {
                (
                    vec![
                        (
                            &res.cross_3v_genomes[0],
                            active_filter_opt(&res.cross_3v_filters[0]),
                            res.cross_3v_detune_cents[0],
                            res.cross_3v_layer_vol[0],
                        ),
                        (
                            &res.cross_3v_genomes[1],
                            active_filter_opt(&res.cross_3v_filters[1]),
                            res.cross_3v_detune_cents[1],
                            v1,
                        ),
                        (
                            &res.cross_3v_genomes[2],
                            active_filter_opt(&res.cross_3v_filters[2]),
                            res.cross_3v_detune_cents[2],
                            v2,
                        ),
                    ],
                    1,
                )
            })
            .collect();
        let losses3 = eval_cross_sid_tiers_batch_ms_ex(
            &tier_specs,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer_full,
            aa_full,
            use_par_full,
        );
        let mut best_l3 = f32::INFINITY;
        let mut best_vp = (cur_v1, cur_v2);
        for (&vp, l) in vol_pairs.iter().zip(losses3.into_iter()) {
            if l.is_finite() && l >= 0.0 && l < best_l3 {
                best_l3 = l;
                best_vp = vp;
            }
        }
        res.cross_3v_loss = best_l3;
        res.cross_3v_layer_vol[1] = best_vp.0;
        res.cross_3v_layer_vol[2] = best_vp.1;
        if res.cross_3v_loss >= best_pre3_full {
            res.has_cross_3v = 0;
            res.cross_3v_loss = best_pre3_full;
        }
    } else {
        res.cross_3v_loss = best_pre3_full;
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn refine_cross_sid_variants_with_buckets_and_48k_polish(
    base_g1: &SidGenome,
    f1: &FilterSpec,
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    ref_feats_full: &[AudioFeatures],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
    brightness: f32,
    search_opts: &SearchOptions,
    extra_1v: &[(SidGenome, FilterSpec)],
    extra_2v: &[(SidGenome, FilterSpec, SidGenome, FilterSpec, u8)],
    extra_3v: &[(SidGenome, FilterSpec, SidGenome, FilterSpec, SidGenome, FilterSpec, u8, u8)],
) -> CrossSidVariantsResult {
    if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let (half_sr, ref_feats_half) =
            prepare_half_rate_refs(trimmed_refs, samp_slice, sample_rate);
        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581, multispeed);
        let mut res = refine_cross_sid_variants_with_buckets_ex(
            base_g1,
            f1,
            samp_slice,
            &ref_feats_half,
            multispeed,
            brightness,
            &renderer_half,
            search_opts,
            extra_1v,
            extra_2v,
            extra_3v,
        );
        rescore_cross_sid_48k_volumes(
            &mut res,
            base_g1,
            f1,
            samp_slice,
            ref_feats_full,
            sample_rate,
            is_6581,
            multispeed,
            brightness,
            search_opts,
        );
        res
    } else {
        let renderer = FastGt2SidRenderer::new(sample_rate, is_6581, multispeed);
        refine_cross_sid_variants_with_buckets_ex(
            base_g1,
            f1,
            samp_slice,
            ref_feats_full,
            multispeed,
            brightness,
            &renderer,
            search_opts,
            extra_1v,
            extra_2v,
            extra_3v,
        )
    }
}

#[cfg(test)]
mod mod_variant_tests {
    use super::*;

    #[test]
    fn test_refine_cross_sid_mod_variants_4v_and_6v() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let renderer = FastGt2SidRenderer::new(48000, false, 4);
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 0.85,
        };
        let mut rm_g = SidGenome::default();
        rm_g.ad = 0x06;
        rm_g.sr = 0x44;
        rm_g.gatetimer = 0x02;
        rm_g.firstwave = 0xFF;
        rm_g.ring_mod_ratio = 1.498;
        set_wt_rows_with_loop(&mut rm_g, &[(0x15, 0x00)], -1);
        let rm_f = FilterSpec::default();

        let mut body_g = SidGenome::default();
        body_g.ad = 0x08;
        body_g.sr = 0xC4;
        body_g.gatetimer = 0x02;
        body_g.firstwave = 0xFF;
        set_wt_rows_with_loop(&mut body_g, &[(0x11, 0x00)], -1);
        let body_f = FilterSpec::default();

        let mut sub_g = SidGenome::default();
        sub_g.ad = 0x08;
        sub_g.sr = 0xC4;
        sub_g.gatetimer = 0x02;
        sub_g.firstwave = 0xFF;
        set_wt_rows_with_loop(&mut sub_g, &[(0x11, 0x00)], -1);

        let (ref_mix, ep_max) = eval::render_cross_sid_mix(
            &[
                (&rm_g, Some(&rm_f), 0.0, 6),
                (&body_g, Some(&body_f), 0.0, 15),
                (&sub_g, None, -1200.0, 15),
            ],
            &sample,
            &renderer,
            true,
        );
        let ref_feats = vec![compute_audio_features(
            &ref_mix,
            renderer.sr,
            sample.midi_pitch,
            Some(sample.gate_sec as f64),
            ep_max,
        )];
        let samples = [sample];
        let rm_only_loss = eval::eval_single_genome_ms_ex(
            &rm_g,
            &samples,
            &ref_feats,
            Some(&rm_f),
            2,
            4,
            0.0,
            &renderer,
            true,
            false,
        );

        let mut cross = CrossSidVariantsResult::default();
        cross.has_cross_2v = 1;
        cross.cross_2v_loss = rm_only_loss + 0.5;
        cross.cross_2v_genomes[0] = body_g;
        cross.cross_2v_genomes[1] = body_g;
        cross.cross_2v_layer_vol = [15, 15];
        let opts = SearchOptions::default();

        let res = refine_cross_sid_mod_variants_ex(
            &cross,
            rm_only_loss + 0.5,
            &rm_g,
            &rm_f,
            rm_only_loss,
            &samples,
            &ref_feats,
            4,
            0.0,
            &renderer,
            &opts,
        );
        assert_eq!(res.has_cross_2v, 1, "expected CrossSid4v result");
        assert!(
            super::super::variants::genome_has_mod_bits(&res.cross_2v_genomes[0]),
            "layer 0 of CrossSid4v should preserve RingMod/Sync bits"
        );
        assert!(
            res.cross_2v_loss < rm_only_loss,
            "expected CrossSid4v ({:.4}) to beat 2V RingMod alone ({:.4})",
            res.cross_2v_loss,
            rm_only_loss
        );
        assert_eq!(res.has_cross_3v, 1, "expected CrossSid6v result for 3-layer target");
        assert!(
            super::super::variants::genome_has_mod_bits(&res.cross_3v_genomes[0]),
            "layer 0 of CrossSid6v should preserve RingMod/Sync bits"
        );
        assert!(
            res.cross_3v_loss < res.cross_2v_loss,
            "expected CrossSid6v ({:.4}) to beat CrossSid4v ({:.4})",
            res.cross_3v_loss,
            res.cross_2v_loss
        );
    }

    #[test]
    fn filter_search_preserves_low_res_candidate_with_keytracking_nibble() {
        let high_res_no_kt = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x0E, // resonance = 14 (> 8), keytracking = 0
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let low_res_with_kt = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x45, // keytracking = 4 (upper nibble!), true resonance = 5 (<= 8)!
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let inactive_zero_mask = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x0F, // ignored because filt_voice_mask == 0
            filt_voice_mask: 0x00,
            ..FilterSpec::default()
        };
        let cands = [(0.50_f32, high_res_no_kt), (0.55_f32, low_res_with_kt)];
        let idx = select_low_res_filter_candidate_idx(&cands)
            .expect("keytracked low-resonance candidate must survive (filt_res & 0x0F) <= 8 filter");
        assert_eq!(idx, 1);
        assert_eq!(cands[idx].1.filt_res, 0x45);
        assert!((cands[idx].0 - 0.55).abs() < 1e-6);
        assert!(is_low_res_or_inactive_filter(&inactive_zero_mask));
    }

    #[test]
    fn select_diverse_cross_sid_seeds_keeps_sole_detuned_and_low_res() {
        let mk = |role: u8, detune: f32| CrossSidCandGroup {
            genome: SidGenome { ad: role + 1, ..SidGenome::default() },
            detune_cents: detune,
            role,
            filters: Vec::new(),
            cand_vols: &[15],
        };
        let library = vec![
            mk(0, 0.0),   // best overall, high-res
            mk(1, 0.0),   // distinct role 1, high-res
            mk(2, 10.0),  // sole detuned seed, high-res
            mk(3, 0.0),   // low-res, non-detuned
        ];
        let hi_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x0D,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let lo_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x50,
            filt_res: 0x45, // keytrack = 4, res = 5
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let primary = vec![
            (0.40_f32, 0, hi_f, 15, 0),
            (0.45_f32, 1, hi_f, 15, 1),
            (0.48_f32, 2, hi_f, 15, 2),
            (0.55_f32, 3, lo_f, 15, 3),
        ];
        let (seeds, sec_idx) = select_diverse_cross_sid_seeds(&library, &primary, &[], 3);
        assert!(sec_idx.is_none());
        assert_eq!(seeds.len(), 3);
        assert!(seeds.iter().any(|s| s.3.abs() > 0.5), "sole detuned seed must survive low-res insertion");
        assert!(
            seeds.iter().any(|s| is_low_res_or_inactive_filter(&s.2)),
            "low-res candidate must be included in top_seeds"
        );
    }
}

