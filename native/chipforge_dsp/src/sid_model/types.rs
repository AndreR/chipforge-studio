pub use chipforge_sid_core::gt2_tables::{
    cutoff_hz_lut, gt2_cutoff_byte_to_hz, gt2_note_to_freq_word, midi_pitch_to_hz, GT2_FREQTBLLO,
    GT2_FREQTBLHI, PAL_FPS, PAL_SID_FREQ_SCALE, RESID_6581_FC, RESID_6581_HZ, RESID_8580_FC,
    RESID_8580_HZ, RESID_WAVETABLES,
};

pub const SID_RATE_PERIODS: [f64; 16] = [
    9.0, 32.0, 63.0, 95.0, 149.0, 220.0, 267.0, 313.0,
    392.0, 977.0, 1954.0, 3126.0, 3907.0, 11720.0, 19532.0, 31251.0,
];

pub const SID_ATT_MS_TBL: [f64; 16] = [
    2.0, 8.0, 16.0, 24.0, 38.0, 56.0, 68.0, 80.0,
    100.0, 250.0, 500.0, 800.0, 1000.0, 3000.0, 5000.0, 8000.0,
];

pub const ERB_BAND_EDGES: [f64; 25] = [
    30.0, 95.0, 150.0, 215.0, 290.0, 380.0,
    485.0, 610.0, 755.0, 925.0, 1125.0, 1360.0,
    1635.0, 1955.0, 2325.0, 2755.0, 3255.0, 3835.0,
    4510.0, 5295.0, 6205.0, 7260.0, 8490.0, 9920.0, 10800.0,
];

pub const RAW_ERB_EAR_WEIGHTS: [f32; 24] = [
    0.55, 0.65, 0.75, 0.85, 0.92, 0.98,
    1.04, 1.10, 1.18, 1.26, 1.34, 1.42,
    1.50, 1.56, 1.60, 1.62, 1.58, 1.48,
    1.34, 1.16, 0.98, 0.82, 0.68, 0.56,
];

pub const SHORT_BAND_EDGES: [f64; 10] = [
    80.0, 260.0, 520.0, 900.0, 1450.0, 2200.0, 3200.0, 4600.0, 6500.0, 9500.0,
];

pub const RAW_SHORT_BAND_WEIGHTS: [f32; 9] = [
    0.70, 0.85, 1.00, 1.15, 1.30, 1.45, 1.50, 1.35, 1.10,
];

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct SidGenome {
    pub ad: u8,
    pub sr: u8,
    pub gatetimer: u8,
    pub firstwave: u8,
    pub role_ch: u8,
    pub has_vib: u8,
    pub vibdelay: u8,
    pub vib_cmp: u8,
    pub vib_shift: u8,
    pub wt_len: u8,
    pub wt_loop: i8,
    pub _pad0: u8,
    pub wt_wave: [u8; 16],
    pub wt_note: [u8; 16],
    pub pt_init: u16,
    pub pt_att_ticks: u8,
    pub pt_att_delta: i8,
    pub pt_lfo_ticks: u8,
    pub pt_lfo_speed: u8,
    pub _pad1: u16,
    pub ring_mod_ratio: f32,
    pub max_gate_sec: f32,
    pub dur_rows: i32,
    pub pt_len: u8,
    pub pt_loop: i8,
    pub _pad2: u16,
    pub pt_l: [u8; 16],
    pub pt_r: [u8; 16],
    pub mod_ratio_end: f32,
    pub mod_sweep_ticks: u8,
    pub _pad3: [u8; 3],
}

impl Default for SidGenome {
    fn default() -> Self {
        let mut wt_wave = [0u8; 16];
        let wt_note = [0u8; 16];
        wt_wave[0] = 0x41;

        Self {
            ad: 0x09,
            sr: 0x88,
            gatetimer: 0x02,
            firstwave: 0x09,
            role_ch: 0,
            has_vib: 0,
            vibdelay: 0,
            vib_cmp: 4,
            vib_shift: 4,
            wt_len: 1,
            wt_loop: -1,
            _pad0: 0,
            wt_wave,
            wt_note,
            pt_init: 0x0580,
            pt_att_ticks: 0,
            pt_att_delta: 0,
            pt_lfo_ticks: 32,
            pt_lfo_speed: 0,
            _pad1: 0,
            ring_mod_ratio: 1.498,
            max_gate_sec: -1.0,
            dur_rows: -1,
            pt_len: 0,
            pt_loop: -1,
            _pad2: 0,
            pt_l: [0u8; 16],
            pt_r: [0u8; 16],
            mod_ratio_end: 0.0,
            mod_sweep_ticks: 0,
            _pad3: [0u8; 3],
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct FilterSpec {
    pub filt_enabled: u8,
    pub filt_mode: u8,
    pub filt_cutoff: u8,
    pub filt_res: u8,
    pub filt_voice_mask: u8,
    pub filt_env_start: u8,
    pub filt_env_ticks: u8,
    pub filt_env_step: i8,
    pub filt_env_delta: i8,
    pub filt_lfo_ticks: u8,
    pub filt_lfo_speed: u8,
    pub filt_stage2_delay: u8,
    pub filt_stage2_mode: u8,
    pub filt_stage2_cutoff: u8,
    pub filt_stage2_res_mask: u8,
    pub ft_len: u8,
    pub ft_loop: i8,
    pub ft_l: [u8; 16],
    pub ft_r: [u8; 16],
}

impl Default for FilterSpec {
    fn default() -> Self {
        Self {
            filt_enabled: 0,
            filt_mode: 0x90,
            filt_cutoff: 0x48,
            filt_res: 2,
            filt_voice_mask: 0x03,
            filt_env_start: 0,
            filt_env_ticks: 0,
            filt_env_step: 0,
            filt_env_delta: 0,
            filt_lfo_ticks: 0,
            filt_lfo_speed: 0,
            filt_stage2_delay: 0,
            filt_stage2_mode: 0,
            filt_stage2_cutoff: 0,
            filt_stage2_res_mask: 0,
            ft_len: 0,
            ft_loop: -1,
            ft_l: [0u8; 16],
            ft_r: [0u8; 16],
        }
    }
}

#[inline]
pub fn is_nohr_lfsr_safe(ad: u8, sr: u8) -> bool {
    let a = (ad >> 4) & 0x0F;
    let d = ad & 0x0F;
    let r = sr & 0x0F;
    d <= r && r <= a
}

#[inline]
pub fn compute_physical_gatetimers(multispeed: i32) -> (u8, u8) {
    let ms = multispeed.max(0);
    let fps = PAL_FPS * if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let gt_hr = ((0.034 * fps).ceil() as i32).clamp(2, 0x3F) as u8;
    let gt_nohr = 0x80 | gt_hr.min(0x0F);
    (gt_hr, gt_nohr)
}

#[inline]
pub fn filter_keytrack_factor(filt_res: u8) -> f32 {
    match (filt_res >> 4) & 0x07 {
        1 => 0.25,
        2 => 0.50,
        3 => 0.75,
        4 => 1.00,
        _ => 0.0,
    }
}

#[inline]
pub fn apply_filter_keytrack(cutoff: u8, midi_pitch: i32, filt_res: u8, is_6581: bool) -> u8 {
    let kt = filter_keytrack_factor(filt_res);
    if kt == 0.0 || midi_pitch == 60 {
        return cutoff;
    }
    let lut = cutoff_hz_lut(is_6581);
    let base_hz = lut[cutoff as usize] as f64;
    let target_hz = base_hz * 2.0f64.powf(((midi_pitch - 60) as f64) * (kt as f64) / 12.0);
    let cut_floor: usize = if is_6581 { 0x34 } else { 0x04 };
    let mut best_c = cut_floor;
    let mut best_diff = f64::INFINITY;
    for (c, &hz) in lut.iter().enumerate().take(0xFF + 1).skip(cut_floor) {
        let diff = ((hz as f64) - target_hz).abs();
        if diff < best_diff {
            best_diff = diff;
            best_c = c;
        }
    }
    best_c as u8
}

pub fn genome_uses_pulse(g: &SidGenome) -> bool {
    let n = (g.wt_len as usize).min(16);
    for &w in &g.wt_wave[..n] {
        if (0x40..0xE0).contains(&w) && (w & 0x40) != 0 {
            return true;
        }
    }
    let fw = g.firstwave;
    (0x40..0xE0).contains(&fw) && (fw & 0x40) != 0
}

#[inline]
pub(crate) fn initial_pulse_width(genome: &SidGenome) -> i32 {
    let init_pw = if genome.pt_len > 0 && genome.pt_l[0] >= 0x80 && genome.pt_l[0] != 0xFF {
        (((genome.pt_l[0] & 0x0F) as i32) << 8) | (genome.pt_r[0] as i32)
    } else {
        (genome.pt_init & 0x0FFF) as i32
    };
    if init_pw == 0 { 0x0800 } else { init_pw }
}

#[inline]
pub(crate) fn genome_has_stbl(genome: &SidGenome, cur_vibdelay: u8) -> bool {
    let vib_cmp = genome.vib_cmp & 0x7F;
    genome.has_vib != 0 || (cur_vibdelay > 0 && vib_cmp > 0 && genome.vib_shift > 0)
}

#[inline]
pub(crate) fn genome_runs_pulse_exec(genome: &SidGenome, init_wt_wave: u8) -> bool {
    let wt_len = (genome.wt_len as usize).min(16);
    let wt_cmd_uses_pulse = (0..wt_len).any(|i| {
        let w = genome.wt_wave[i];
        let n = genome.wt_note[i];
        (w == 0xF7 && (0x40..0xE0).contains(&n) && (n & 0x40) != 0) || (w == 0xF9 && n > 0)
    });
    genome_uses_pulse(genome)
        || genome.pt_len > 0
        || ((0x40..0xE0).contains(&init_wt_wave) && (init_wt_wave & 0x40) != 0)
        || wt_cmd_uses_pulse
}

#[inline]
pub(crate) fn filter_is_active_for_voice_bit(sf: &FilterSpec, voice_bit: u8) -> bool {
    sf.filt_enabled != 0
        && ((sf.filt_voice_mask & voice_bit) != 0
            || (sf.ft_len > 0
                && (0..(sf.ft_len as usize).min(16)).any(|i| {
                    sf.ft_l[i] >= 0x80 && sf.ft_l[i] != 0xFF && (sf.ft_r[i] & voice_bit) != 0
                })))
}

#[inline]
pub(crate) fn normalize_fmode_for_single_voice(frame_fmode: &mut [u8], voice_bit: u8) {
    if voice_bit != 0x01 {
        for m in frame_fmode.iter_mut() {
            *m = (*m & 0xF0) | u8::from((*m & voice_bit) != 0);
        }
    }
}

pub(crate) fn genome_patch_flags(g: &SidGenome, f: Option<&FilterSpec>) -> u32 {
    let wt_len = (g.wt_len as usize).min(16);
    let mut has_porta = false;
    let mut has_pitch_wt = false;
    let mut has_ring_sync = g.firstwave < 0xFE && (g.firstwave & 0x06) != 0;
    let mut has_noise = g.firstwave < 0xFE && (g.firstwave & 0x80) != 0;

    for i in 0..wt_len {
        let w = g.wt_wave[i];
        let n = g.wt_note[i];
        if w >= 0xF0 {
            let cmd = w & 0x0F;
            if cmd == 0x01 || cmd == 0x02 {
                has_porta = true;
            } else if cmd == 0x07 && (n & 0x06) != 0 {
                has_ring_sync = true;
            }
        } else {
            if w > 0x0F && (w & 0x06) != 0 {
                has_ring_sync = true;
            }
            if w > 0x0F && (w & 0x80) != 0 {
                has_noise = true;
            }
            if n != 0x80 && n != 0 {
                has_pitch_wt = true;
            }
        }
    }

    let has_self_osc = f.is_some_and(|fl| {
        fl.filt_enabled != 0
            && ((fl.filt_res & 0x0F) >= 12
                || fl.ft_len > 0
                || (fl.filt_stage2_delay > 0 && ((fl.filt_stage2_res_mask >> 4) & 0x0F) >= 12))
    });

    let pitch_static = g.has_vib == 0
        && g.vibdelay == 0
        && !has_porta
        && !has_pitch_wt
        && !has_ring_sync
        && !has_noise
        && !has_self_osc;

    let tick_static = pitch_static
        && g.wt_len <= 1
        && g.pt_lfo_speed == 0
        && g.pt_len == 0
        && (g.pt_att_ticks == 0 || g.pt_att_delta == 0)
        && f.is_none_or(|fl| {
            fl.filt_enabled == 0
                || (fl.filt_lfo_speed == 0
                    && fl.ft_len == 0
                    && (fl.filt_env_ticks == 0
                        || (fl.filt_env_step == 0 && fl.filt_env_delta == 0))
                    && fl.filt_stage2_delay == 0)
        });

    let mut flags = 0u32;
    if pitch_static {
        flags |= 1;
    }
    if tick_static {
        flags |= 2;
    }
    flags
}

pub fn sanitize_pulsetable(g: &mut SidGenome) {
    let n = (g.wt_len as usize).min(16);
    let mut has_comb_pulse = false;
    for &wf in &g.wt_wave[..n] {
        let hi = wf & 0xF0;
        if hi == 0x50 || hi == 0x60 || hi == 0x70 {
            has_comb_pulse = true;
            break;
        }
    }
    let pw_init_lo: i32 = if has_comb_pulse { 0x0200 } else { 0x0018 };
    let pw_init_hi: i32 = if has_comb_pulse { 0x0760 } else { 0x08C0 };
    let att_pw_lo: i32 = if has_comb_pulse { 0x01C0 } else { 0x0018 };
    let att_pw_hi: i32 = if has_comb_pulse { 0x07A0 } else { 0x0A00 };
    let lfo_pw_hi: i32 = if has_comb_pulse { 0x07E0 } else { 0x0E40 };

    let pw = (g.pt_init as i32).clamp(pw_init_lo, pw_init_hi);
    let mut att_t = (g.pt_att_ticks as i32).clamp(0, 127);
    let mut att_d = (g.pt_att_delta as i32).clamp(-32, 32);
    let base_lfo_pw = if att_t > 0 && att_d != 0 {
        let end_pw = pw + att_t * att_d;
        if end_pw < att_pw_lo {
            att_d = ((att_pw_lo - pw) / att_t.max(1)).max(-32);
        } else if end_pw > att_pw_hi {
            att_d = ((att_pw_hi - pw) / att_t.max(1)).min(32);
        }
        pw + att_t * att_d
    } else {
        att_t = 0;
        att_d = 0;
        pw
    };

    let raw_lfo_s = g.pt_lfo_speed as i32;
    let (lfo_t, lfo_s) = if raw_lfo_s <= 0 {
        (0, 0)
    } else {
        let mut lt = (g.pt_lfo_ticks as i32).clamp(2, 127);
        let mut ls = raw_lfo_s.clamp(1, 28);
        while base_lfo_pw + lt * ls > lfo_pw_hi && ls > 1 {
            ls -= 1;
        }
        if base_lfo_pw + lt * ls > lfo_pw_hi {
            let max_t = (lfo_pw_hi - base_lfo_pw) / ls.max(1);
            if max_t >= 2 {
                lt = max_t;
            } else {
                lt = 0;
                ls = 0;
            }
        }
        (lt, ls)
    };
    g.pt_init = pw as u16;
    g.pt_att_ticks = att_t as u8;
    g.pt_att_delta = att_d as i8;
    g.pt_lfo_ticks = lfo_t as u8;
    g.pt_lfo_speed = lfo_s as u8;
}

/// Returns `true` iff `g` produces at least one explicit SID oscillator waveform
/// via `firstwave` (`0x10..0xDF`), a WT waveform row (`0x10..0xDF`), or WT command `0xF7` (`0x10..0xDF`).
#[inline]
pub fn genome_has_explicit_waveform(g: &SidGenome) -> bool {
    if (0x10..0xE0).contains(&g.firstwave) {
        return true;
    }
    let n = (g.wt_len as usize).min(16);
    for i in 0..n {
        let w = g.wt_wave[i];
        if (0x10..0xE0).contains(&w) {
            return true;
        }
        if w == 0xF7 && (0x10..0xE0).contains(&g.wt_note[i]) {
            return true;
        }
    }
    false
}

/// Ensures `g` contains at least one explicit waveform row (`0x10..0xDF`) so `NO_WF` genomes
/// (e.g. `[0xF5:5C]` without a waveform byte) can never survive search, mutation, or compact truncation.
pub fn enforce_explicit_waveform_invariant(g: &mut SidGenome, fallback_wave: u8) {
    if genome_has_explicit_waveform(g) {
        return;
    }
    let wf = if (0x10..0xE0).contains(&fallback_wave) {
        fallback_wave
    } else {
        0x41
    };
    let n = (g.wt_len as usize).min(16);
    if n == 0 {
        g.wt_wave[0] = wf;
        g.wt_note[0] = 0x00;
        g.wt_len = 1;
        g.wt_loop = -1;
    } else if n < 16 {
        g.wt_wave[n] = wf;
        g.wt_note[n] = 0x00;
        g.wt_len = (n + 1) as u8;
    } else {
        g.wt_wave[n - 1] = wf;
        g.wt_note[n - 1] = 0x00;
    }
}

pub fn enforce_nohr_noise_invariant(g: &mut SidGenome, multispeed: i32) {
    let gt = g.gatetimer;
    let n = (g.wt_len as usize).min(16);
    let a_nib = (g.ad >> 4) & 0x0F;
    let has_leading_noise = n > 0 && g.wt_wave[0] == 0x81;
    if (gt & 0x80) == 0 && a_nib >= 4 && !has_leading_noise {
        let (_, gt_nohr) = compute_physical_gatetimers(multispeed);
        g.gatetimer = gt_nohr;
        g.firstwave = 0xFF;
        return;
    }
    if (gt & 0x80) == 0 || !has_leading_noise {
        return;
    }
    if a_nib >= 3 && n >= 2 {
        let mut start = 1usize;
        while n - start >= 2 && (0x01..=0x0F).contains(&g.wt_wave[start]) {
            start += 1;
        }
        // Only strip leading 0x81 if an actual concrete oscillator waveform (0x10..0xDF) follows,
        // never when only silent (0xE0..0xEF) or WT command (0xF0..0xFF, e.g. 0xF5/0xF6) rows follow.
        let remaining_has_wf = (start..n).any(|idx| {
            let w = g.wt_wave[idx];
            (0x10..0xE0).contains(&w) || (w == 0xF7 && (0x10..0xE0).contains(&g.wt_note[idx]))
        });
        if start < n && (0x10..0xE0).contains(&g.wt_wave[start]) && remaining_has_wf {
            let new_len = n - start;
            for i in 0..new_len {
                g.wt_wave[i] = g.wt_wave[start + i];
                g.wt_note[i] = g.wt_note[start + i];
            }
            for i in new_len..16 {
                g.wt_wave[i] = 0;
                g.wt_note[i] = 0;
            }
            g.wt_len = new_len as u8;
            g.wt_loop = -1;
            return;
        }
    }
    let (gt_hr, _) = compute_physical_gatetimers(multispeed);
    g.gatetimer = gt_hr;
    g.firstwave = 0xFF;
}

/// Encodes `delay_frames` (`0..=49`) as a leading silent delay step (`0xE0`, plus up to 3 wait rows `0x00..=0x0F`)
/// at the start of `g`'s GT2 wavetable so the GT2/SidFont format remains 100% compatible.
pub fn with_silent_delay(g: &SidGenome, delay_frames: u8) -> SidGenome {
    let d = delay_frames.min(49);
    if d == 0 {
        return *g;
    }
    let mut out = *g;
    let orig_len = (out.wt_len as usize).min(16);
    // Avoid stacking duplicate leading silent delays if already present
    if orig_len > 0 && out.wt_wave[0] == 0xE0 {
        return out;
    }
    let mut delay_rows: Vec<u8> = Vec::with_capacity(4);
    delay_rows.push(0xE0); // 1 frame silent gate-off
    let mut rem = d - 1;
    while rem > 0 && delay_rows.len() < 4 {
        let chunk = rem.min(16);
        delay_rows.push(chunk - 1); // 0x00 waits 1 frame, 0x0F waits 16 frames
        rem -= chunk;
    }
    let prepend_len = delay_rows.len();
    let max_orig = 16usize - prepend_len;
    let keep_len = if orig_len == 0 { 1 } else { orig_len.min(max_orig) };
    let mut new_wave = [0u8; 16];
    let mut new_note = [0u8; 16];
    for (i, &w) in delay_rows.iter().enumerate() {
        new_wave[i] = w;
        new_note[i] = 0x80;
    }
    if orig_len == 0 {
        new_wave[prepend_len] = 0x41;
        new_note[prepend_len] = 0x00;
    } else {
        new_wave[prepend_len..prepend_len + keep_len].copy_from_slice(&out.wt_wave[..keep_len]);
        new_note[prepend_len..prepend_len + keep_len].copy_from_slice(&out.wt_note[..keep_len]);
    }
    out.wt_wave = new_wave;
    out.wt_note = new_note;
    out.wt_len = (prepend_len + keep_len) as u8;
    if out.wt_loop >= 0 {
        let shifted_loop = (out.wt_loop as usize) + prepend_len;
        out.wt_loop = if shifted_loop < (out.wt_len as usize) {
            shifted_loop as i8
        } else {
            -1
        };
    }
    out.firstwave = 0xFF;
    out
}

#[derive(Clone, Debug)]
pub struct VoiceFrameSequence {
    pub frame_ctrl: Vec<u8>,
    pub frame_freq: Vec<u16>,
    pub frame_pw: Vec<u16>,
    pub frame_ad: Vec<u8>,
    pub frame_sr: Vec<u8>,
    pub n_frames: usize,
    pub has_test_f0: bool,
}

#[inline]
pub(crate) fn apply_detune_freq(raw_freq: u16, detune_ratio: Option<f64>) -> u16 {
    match detune_ratio {
        Some(ratio) if raw_freq > 0 => {
            ((raw_freq as f64) * ratio).round().clamp(1.0, 65535.0) as u16
        }
        _ => raw_freq,
    }
}


#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SidSequenceNote {
    pub start_sec: f32,
    pub gate_sec: f32,
    pub midi_pitch: i32,
    pub velocity_dyn: f32,
    pub channel: i32,
    pub tier_index: i32,
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SidSequenceTier {
    pub layer_offset: u32,
    pub layer_count: u32,
    pub voices_per_chip: u8,
    pub target_chip: u8,
    pub is_same_chip: u8,
    pub _pad: u8,
}

#[derive(Clone, Copy, Debug)]
pub struct SequenceLayerSpec {
    pub genome: SidGenome,
    pub filter: FilterSpec,
    pub detune_cents: f32,
    pub vol: u8,
}


#[inline]
pub(crate) fn genome_uses_mod_flag(g: &SidGenome) -> bool {
    if g.firstwave < 0xFE && (g.firstwave & 0x06) != 0 {
        return true;
    }
    let wl = (g.wt_len as usize).min(16);
    for &w in &g.wt_wave[..wl] {
        if (0x10..0xE0).contains(&w) && (w & 0x06) != 0 {
            return true;
        }
    }
    false
}
