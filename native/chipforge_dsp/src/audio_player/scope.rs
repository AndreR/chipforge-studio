use super::engine::{
    AudioData, CTRL_STRIDE, LIVE_RING, LIVE_RING_LEN, MAX_SCOPE_VOICES, MAX_SID_CHIPS, PLAYER,
    VICE_STEREO_MODE,
};
use realfft::num_complex::Complex;
use realfft::{RealFftPlanner, RealToComplex};
use std::cell::RefCell;
use std::f32::consts::TAU;
use std::sync::atomic::Ordering;
use std::sync::{Arc, LazyLock};

const SPECTRUM_FFT_N: usize = 2048;

static SPECTRUM_FFT_PLAN: LazyLock<Arc<dyn RealToComplex<f32>>> = LazyLock::new(|| {
    let mut planner = RealFftPlanner::<f32>::new();
    planner.plan_fft_forward(SPECTRUM_FFT_N)
});

static SPECTRUM_HANN_WIN: LazyLock<[f32; SPECTRUM_FFT_N]> = LazyLock::new(|| {
    std::array::from_fn(|i| 0.5 * (1.0 - (TAU * i as f32 / (SPECTRUM_FFT_N - 1) as f32).cos()))
});

struct SpectrumFftScratch {
    input: [f32; SPECTRUM_FFT_N],
    spectrum: Vec<Complex<f32>>,
    scratch: Vec<Complex<f32>>,
}

impl SpectrumFftScratch {
    fn new() -> Self {
        let plan = &*SPECTRUM_FFT_PLAN;
        Self {
            input: [0.0_f32; SPECTRUM_FFT_N],
            spectrum: plan.make_output_vec(),
            scratch: plan.make_scratch_vec(),
        }
    }
}

thread_local! {
    static SPECTRUM_SCRATCH: RefCell<SpectrumFftScratch> = RefCell::new(SpectrumFftScratch::new());
}

/// Extracts a 4x-strided oscilloscope window centered on the nearest rising zero-crossing
/// around `pos`, reading samples in `[0, avail)` via `sample_at`.
#[inline]
fn extract_zero_crossed_scope(
    avail: usize,
    pos: usize,
    out_scope: &mut [f32],
    sample_at: impl Fn(usize) -> f32,
) {
    if out_scope.is_empty() || avail == 0 {
        return;
    }
    const STRIDE: usize = 4;
    let half_win = (out_scope.len() * STRIDE) / 2;
    let search_half = half_win.min(512);
    let mut center = pos;
    let max_idx = avail.saturating_sub(2);
    for d in 0..=search_half {
        if pos >= d {
            let f = pos - d;
            if f < max_idx && sample_at(f) <= 0.0 && sample_at(f + 1) > 0.0 {
                center = f;
                break;
            }
        }
        let f2 = pos + d;
        if d > 0 && f2 < max_idx && sample_at(f2) <= 0.0 && sample_at(f2 + 1) > 0.0 {
            center = f2;
            break;
        }
    }
    let start = center.saturating_sub(half_win);
    for (i, dst) in out_scope.iter_mut().enumerate() {
        let f = start + i * STRIDE;
        if f < avail {
            *dst = sample_at(f).clamp(-1.0, 1.0);
        }
    }
}

pub fn get_scope_and_spectrum(out_scope: &mut [f32], out_bins: &mut [f32]) {
    let is_playing = PLAYER.is_playing.load(Ordering::Relaxed);
    if !is_playing {
        if let Ok(ring) = LIVE_RING.lock() {
            if ring.active {
                let mut linear = [0.0_f32; LIVE_RING_LEN];
                let wp = ring.write_pos;
                for i in 0..LIVE_RING_LEN {
                    linear[i] = ring.buf[(wp + i) & (LIVE_RING_LEN - 1)];
                }
                let sr = ring.sample_rate;
                drop(ring);
                fill_scope_and_fft_from_mono(&linear, sr, out_scope, out_bins);
                return;
            }
        }
    }
    let pos = PLAYER.frame_pos.load(Ordering::Relaxed);
    if !is_playing {
        let total = PLAYER
            .buffer
            .lock()
            .map(|g| g.data.total_frames())
            .unwrap_or(0);
        if pos == 0 || pos >= total {
            out_scope.fill(0.0);
            out_bins.fill(0.0);
            return;
        }
    }
    get_scope_and_spectrum_impl(None, out_scope, out_bins);
}

/// Extracts a rising-zero-crossing triggered oscilloscope window for a single SID voice
/// from the real rendered per-voice PCM buffer at the current playback position.
pub fn get_voice_scope(voice_idx: usize, out_scope: &mut [f32]) -> bool {
    get_voice_scope_impl(voice_idx, None, out_scope)
}

/// Extracts a rising-zero-crossing triggered oscilloscope window for a single SID voice
/// at an explicit `frame_pos` (for offline MP4/stage export).
pub fn get_voice_scope_at(voice_idx: usize, frame_pos: usize, out_scope: &mut [f32]) -> bool {
    get_voice_scope_impl(voice_idx, Some(frame_pos), out_scope)
}

fn get_voice_scope_impl(voice_idx: usize, explicit_pos: Option<usize>, out_scope: &mut [f32]) -> bool {
    out_scope.fill(0.0);
    if out_scope.is_empty() || voice_idx >= MAX_SCOPE_VOICES {
        return false;
    }
    if explicit_pos.is_none()
        && (PLAYER.live_voice_mute_mask.load(Ordering::Relaxed) & (1u16 << voice_idx)) != 0
    {
        return true;
    }

    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return false,
    };
    let total = data.total_frames();
    let avail = data.buffered_frames().min(total);
    if total == 0 || voice_idx >= data.voice_count() {
        return false;
    }
    if data.voice_is_empty(voice_idx) {
        // Per-voice capture is active, this voice simply has no notes (silent).
        return true;
    }

    let buf_len = data.voice_len(voice_idx, avail);
    let pos = match explicit_pos {
        Some(p) => p.min(buf_len),
        None => {
            let p = PLAYER.frame_pos.load(Ordering::Relaxed).min(buf_len);
            if !PLAYER.is_playing.load(Ordering::Relaxed) && (p == 0 || p >= total) {
                return true;
            }
            p
        }
    };
    if buf_len == 0 {
        return true;
    }
    // 4x stride gives a ~11.6 ms window for 128 display points @ 44.1 kHz (~0.8 cycles at 65 Hz,
    // ~5 cycles at 440 Hz), centered on the nearest rising zero-crossing to `pos` so pitch changes
    // stay visually locked to the center of the scope (matching the MP4 video generator).
    extract_zero_crossed_scope(buf_len, pos, out_scope, |f| {
        data.voice_sample_f32(voice_idx, f)
    });
    true
}

/// Returns the live SID hardware voice control register (`$D404/$D40B/$D412`) at the current
/// playback position for `voice_idx`, or `-1` when per-tick control telemetry is unavailable.
pub fn get_voice_ctrl(voice_idx: usize) -> i32 {
    get_voice_ctrl_impl(voice_idx, None)
}

/// Returns the SID hardware voice control register (`$D404/$D40B/$D412`) at an explicit `frame_pos`.
pub fn get_voice_ctrl_at(voice_idx: usize, frame_pos: usize) -> i32 {
    get_voice_ctrl_impl(voice_idx, Some(frame_pos))
}

fn get_voice_ctrl_impl(voice_idx: usize, explicit_pos: Option<usize>) -> i32 {
    if voice_idx >= MAX_SCOPE_VOICES {
        return -1;
    }
    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return -1,
    };
    let AudioData::Progressive(p) = data else {
        return -1;
    };
    let Some(ctrls) = p.voice_ctrl.get(voice_idx) else {
        return -1;
    };
    if ctrls.is_empty() || p.total_frames == 0 {
        return -1;
    }
    let avail = p.buffered_frames.load(Ordering::Acquire).min(p.total_frames);
    if avail == 0 {
        return 0;
    }
    let pos = match explicit_pos {
        Some(fp) => fp.min(avail.saturating_sub(1)),
        None => {
            let fp = PLAYER.frame_pos.load(Ordering::Relaxed).min(avail.saturating_sub(1));
            if !PLAYER.is_playing.load(Ordering::Relaxed) && (fp == 0 || fp >= p.total_frames.saturating_sub(1)) {
                return 0;
            }
            fp
        }
    };
    let blk = (pos / CTRL_STRIDE).min(ctrls.len().saturating_sub(1));
    ctrls[blk].load(Ordering::Relaxed) as i32
}

/// Returns a snapshot of the 25 SID hardware registers (`$D400`–`$D418`) for `chip_idx` at the current playhead.
pub fn get_chip_regs(chip_idx: usize) -> Option<[u8; 25]> {
    get_chip_regs_impl(chip_idx, None)
}

/// Returns a snapshot of the 25 SID hardware registers (`$D400`–`$D418`) for `chip_idx` at an explicit `frame_pos`.
pub fn get_chip_regs_at(chip_idx: usize, frame_pos: usize) -> Option<[u8; 25]> {
    get_chip_regs_impl(chip_idx, Some(frame_pos))
}

fn get_chip_regs_impl(chip_idx: usize, explicit_pos: Option<usize>) -> Option<[u8; 25]> {
    if chip_idx >= MAX_SID_CHIPS {
        return None;
    }
    let data = PLAYER.buffer.lock().ok()?.data.clone();
    let AudioData::Progressive(p) = data else {
        return None;
    };
    let regs_vec = p.chip_regs.get(chip_idx)?;
    if regs_vec.is_empty() || p.total_frames == 0 {
        return None;
    }
    let avail = p.buffered_frames.load(Ordering::Acquire).min(p.total_frames);
    if avail == 0 {
        return None;
    }
    let pos = match explicit_pos {
        Some(fp) => fp.min(avail.saturating_sub(1)),
        None => PLAYER.frame_pos.load(Ordering::Relaxed).min(avail.saturating_sub(1)),
    };
    let blk = (pos / CTRL_STRIDE).min(regs_vec.len().saturating_sub(1));
    let slot = &regs_vec[blk];
    Some(std::array::from_fn(|i| slot[i].load(Ordering::Relaxed)))
}

/// Extracts a zero-crossing-aligned post-filter mono scope window for a SID chip (voices chip*3..chip*3+3).
pub fn get_chip_scope(chip_idx: usize, out_scope: &mut [f32]) -> bool {
    get_chip_scope_impl(chip_idx, None, out_scope)
}

/// Extracts a zero-crossing-aligned post-filter mono scope window for a SID chip at an explicit `frame_pos`.
pub fn get_chip_scope_at(chip_idx: usize, frame_pos: usize, out_scope: &mut [f32]) -> bool {
    get_chip_scope_impl(chip_idx, Some(frame_pos), out_scope)
}

fn get_chip_scope_impl(chip_idx: usize, explicit_pos: Option<usize>, out_scope: &mut [f32]) -> bool {
    out_scope.fill(0.0);
    if out_scope.is_empty() || chip_idx >= MAX_SCOPE_VOICES / 3 {
        return false;
    }

    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return false,
    };
    let total = data.total_frames();
    let avail = data.buffered_frames().min(total);
    let base_v = chip_idx * 3;
    if total == 0 || base_v >= data.voice_count() {
        return false;
    }
    let mute_mask = if explicit_pos.is_none() {
        PLAYER.live_voice_mute_mask.load(Ordering::Relaxed)
    } else {
        0
    };
    let mut active_voices = [0usize; 3];
    let mut active_lens = [0usize; 3];
    let mut active_cnt = 0usize;
    let mut max_len = 0usize;
    for k in 0..3 {
        let v_idx = base_v + k;
        if (mute_mask & (1u16 << v_idx)) != 0 {
            continue;
        }
        if v_idx < data.voice_count() && !data.voice_is_empty(v_idx) {
            let v_len = data.voice_len(v_idx, avail);
            active_voices[active_cnt] = v_idx;
            active_lens[active_cnt] = v_len;
            max_len = max_len.max(v_len);
            active_cnt += 1;
        }
    }
    if active_cnt == 0 || max_len == 0 {
        return true;
    }

    let pos = match explicit_pos {
        Some(p) => p.min(max_len),
        None => {
            let p = PLAYER.frame_pos.load(Ordering::Relaxed).min(max_len);
            if !PLAYER.is_playing.load(Ordering::Relaxed) && (p == 0 || p >= total) {
                return true;
            }
            p
        }
    };

    let chip_gain = 1.0 / (active_cnt as f32).sqrt();
    let sample_chip = |f: usize| -> f32 {
        let mut sum = 0.0_f32;
        for idx in 0..active_cnt {
            if f < active_lens[idx] {
                sum += data.voice_sample_f32(active_voices[idx], f);
            }
        }
        sum * chip_gain
    };

    extract_zero_crossed_scope(max_len, pos, out_scope, sample_chip);
    true
}

fn fill_scope_and_fft_from_mono(mono: &[f32], sr: u32, out_scope: &mut [f32], out_bins: &mut [f32]) {
    out_scope.fill(0.0);
    out_bins.fill(0.0);
    if mono.is_empty() {
        return;
    }
    if !out_scope.is_empty() {
        const STRIDE: usize = 4;
        let half_win = (out_scope.len() * STRIDE) / 2;
        let anchor = mono.len().saturating_sub(half_win + 1);
        extract_zero_crossed_scope(mono.len(), anchor, out_scope, |f| mono[f]);
    }
    if !out_bins.is_empty() {
        compute_windowed_log_spectrum_bins(sr, out_bins, |input, hann| {
            input.fill(0.0);
            let start = mono.len().saturating_sub(SPECTRUM_FFT_N);
            let avail = mono.len().min(SPECTRUM_FFT_N);
            let pad = SPECTRUM_FFT_N - avail;
            for i in 0..avail {
                input[pad + i] = mono[start + i] * hann[pad + i];
            }
        });
    }
}

fn compute_windowed_log_spectrum_bins(
    sr: u32,
    out_bins: &mut [f32],
    fill_input: impl FnOnce(&mut [f32; SPECTRUM_FFT_N], &[f32; SPECTRUM_FFT_N]),
) {
    let num_bins = out_bins.len();
    if num_bins == 0 {
        return;
    }
    let plan = &*SPECTRUM_FFT_PLAN;
    let hann = &*SPECTRUM_HANN_WIN;
    SPECTRUM_SCRATCH.with(|cell| {
        let mut scratch = cell.borrow_mut();
        let s = &mut *scratch;
        fill_input(&mut s.input, hann);
        if plan
            .process_with_scratch(&mut s.input, &mut s.spectrum, &mut s.scratch)
            .is_err()
        {
            return;
        }
        let nyq = (sr as f32 * 0.5).max(1000.0);
        let f_min = 55.0_f32;
        let f_max = 10000.0_f32.min(nyq);
        let bin_hz = sr as f32 / SPECTRUM_FFT_N as f32;
        // Compensate Hann window coherent gain (~0.5) so full-scale sine yields ~1.0 magnitude
        let norm_div = SPECTRUM_FFT_N as f32 * 0.125;
        let max_k = s.spectrum.len().saturating_sub(1);

        for (b, dst) in out_bins.iter_mut().enumerate() {
            let t0 = b as f32 / num_bins as f32;
            let t1 = (b + 1) as f32 / num_bins as f32;
            let hz0 = f_min * (f_max / f_min).powf(t0);
            let hz1 = f_min * (f_max / f_min).powf(t1);
            let fk0 = (hz0 / bin_hz).clamp(1.0, max_k as f32);
            let fk1 = (hz1 / bin_hz).clamp(fk0, max_k as f32);

            let mag = if fk1 - fk0 < 1.0 {
                // Sub-bin linear interpolation for narrow low-frequency log bands
                let f_mid = ((hz0 * hz1).sqrt() / bin_hz).clamp(1.0, max_k as f32);
                let k_lo = (f_mid.floor() as usize).min(max_k);
                let k_hi = (k_lo + 1).min(max_k);
                let frac = f_mid - k_lo as f32;
                let m0 = s.spectrum[k_lo].norm() / norm_div;
                let m1 = s.spectrum[k_hi].norm() / norm_div;
                m0 * (1.0 - frac) + m1 * frac
            } else {
                let k0 = (fk0.floor() as usize).clamp(1, max_k);
                let k1 = (fk1.ceil() as usize).clamp(k0 + 1, s.spectrum.len());
                let mut peak = 0.0_f32;
                for &c in &s.spectrum[k0..k1] {
                    let m = c.norm() / norm_div;
                    if m > peak {
                        peak = m;
                    }
                }
                peak
            };
            let db = 20.0 * (mag + 1e-6).log10();
            *dst = ((db + 50.0) / 46.0).clamp(0.0, 1.0);
        }
    });
}

/// Extracts a centered oscilloscope window and log-spaced FFT spectrum bins at a specific frame position.
pub fn get_scope_and_spectrum_at(frame_pos: usize, out_scope: &mut [f32], out_bins: &mut [f32]) {
    get_scope_and_spectrum_impl(Some(frame_pos), out_scope, out_bins);
}

fn get_scope_and_spectrum_impl(
    explicit_pos: Option<usize>,
    out_scope: &mut [f32],
    out_bins: &mut [f32],
) {
    out_scope.fill(0.0);
    out_bins.fill(0.0);

    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return,
    };
    let total = data.total_frames();
    let avail = data.buffered_frames().min(total);
    let sr = data.sample_rate();
    if avail == 0 || data.is_empty() {
        return;
    }

    let pos = match explicit_pos {
        Some(p) => p.min(avail),
        None => PLAYER.frame_pos.load(Ordering::Relaxed).min(avail),
    };
    let (mute_mask, stereo_mode) = if explicit_pos.is_none() {
        (
            PLAYER.live_voice_mute_mask.load(Ordering::Relaxed),
            VICE_STEREO_MODE.load(Ordering::Relaxed),
        )
    } else {
        (0, 0)
    };

    if !out_scope.is_empty() {
        extract_zero_crossed_scope(avail, pos, out_scope, |f| {
            let (l, r) = data.sample_lr_with_mute(f, mute_mask, stereo_mode);
            0.5 * (l + r)
        });
    }

    if !out_bins.is_empty() {
        let start = pos.saturating_sub(SPECTRUM_FFT_N / 2);
        compute_windowed_log_spectrum_bins(sr, out_bins, |input, hann| {
            for (i, dst) in input.iter_mut().enumerate() {
                let f = start + i;
                *dst = if f < avail {
                    let (l, r) = data.sample_lr_with_mute(f, mute_mask, stereo_mode);
                    0.5 * (l + r) * hann[i]
                } else {
                    0.0
                };
            }
        });
    }
}
