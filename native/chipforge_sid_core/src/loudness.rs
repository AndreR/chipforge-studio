use crate::sid_parser::SidParseError;
use crate::sid_player::SidPlayer;
use crate::sng_parser::SngParseError;
use crate::sng_player::SngPlayer;
use std::f64::consts::PI;

/// Spotify-style integrated loudness target (LUFS).
pub const TARGET_LUFS: f64 = -14.0;
/// Peak headroom ceiling (dBFS) so normalization never clips sharp C64 transients.
pub const PEAK_CEILING_DB: f64 = -1.0;
/// Safety bound for maximum static gain boost/cut (dB).
pub const MAX_GAIN_DB: f64 = 18.0;

const SCAN_SAMPLE_RATE: u32 = 22_050;
const MAX_SCAN_SEC: usize = 15 * 60;
const ABS_GATE_LUFS: f64 = -70.0;
const REL_GATE_LU: f64 = -10.0;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct LoudnessReport {
    pub lufs: f64,
    pub peak_db: f64,
    pub gain_db: f64,
    pub duration_sec: f64,
}

#[derive(Clone, Copy)]
struct Biquad {
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
    z1: f64,
    z2: f64,
}

impl Biquad {
    fn new(b0: f64, b1: f64, b2: f64, a1: f64, a2: f64) -> Self {
        Self { b0, b1, b2, a1, a2, z1: 0.0, z2: 0.0 }
    }

    #[inline]
    fn process(&mut self, x: f64) -> f64 {
        let y = self.b0 * x + self.z1;
        self.z1 = self.b1 * x - self.a1 * y + self.z2;
        self.z2 = self.b2 * x - self.a2 * y;
        y
    }
}

/// Computes ITU-R BS.1770-4 K-weighting stage 1 (high shelf) and stage 2 (RLB high-pass)
/// biquads via bilinear transform for any sample rate.
fn bs1770_k_weight(sample_rate: f64) -> (Biquad, Biquad) {
    // Stage 1: +4 dB high-shelf pre-filter
    let db = 3.999_843_853_973_347;
    let f0_1 = 1681.974_450_955_533;
    let q_1 = 0.707_175_236_955_419_6;
    let k1 = (PI * f0_1 / sample_rate).tan();
    let vh = 10.0_f64.powf(db / 20.0);
    let vb = vh.powf(0.499_666_774_154_541_6);
    let a0_1 = 1.0 + k1 / q_1 + k1 * k1;
    let s1 = Biquad::new(
        (vh + vb * k1 / q_1 + k1 * k1) / a0_1,
        2.0 * (k1 * k1 - vh) / a0_1,
        (vh - vb * k1 / q_1 + k1 * k1) / a0_1,
        2.0 * (k1 * k1 - 1.0) / a0_1,
        (1.0 - k1 / q_1 + k1 * k1) / a0_1,
    );

    // Stage 2: RLB high-pass weighting filter
    let f0_2 = 38.135_470_876_024_44;
    let q_2 = 0.500_327_037_323_877_3;
    let k2 = (PI * f0_2 / sample_rate).tan();
    let a0_2 = 1.0 + k2 / q_2 + k2 * k2;
    let s2 = Biquad::new(
        1.0,
        -2.0,
        1.0,
        2.0 * (k2 * k2 - 1.0) / a0_2,
        (1.0 - k2 / q_2 + k2 * k2) / a0_2,
    );
    (s1, s2)
}

#[derive(Default)]
struct LoudnessAccumulator {
    sr: u32,
    hop_len: usize,
    hop_sum: f64,
    hop_count: usize,
    hops: Vec<f64>,
    peak: f64,
    total_frames: usize,
    l1: Option<Biquad>,
    l2: Option<Biquad>,
    r1: Option<Biquad>,
    r2: Option<Biquad>,
}

impl LoudnessAccumulator {
    fn new(sr: u32) -> Self {
        let (l1, l2) = bs1770_k_weight(sr as f64);
        let (r1, r2) = bs1770_k_weight(sr as f64);
        Self {
            sr,
            hop_len: (sr as usize / 10).max(1),
            l1: Some(l1),
            l2: Some(l2),
            r1: Some(r1),
            r2: Some(r2),
            ..Self::default()
        }
    }

    fn push_block(&mut self, left: &[f32], right: &[f32]) {
        let (l1, l2) = (self.l1.as_mut().unwrap(), self.l2.as_mut().unwrap());
        let (r1, r2) = (self.r1.as_mut().unwrap(), self.r2.as_mut().unwrap());
        for (&lf, &rf) in left.iter().zip(right.iter()) {
            let l = lf as f64;
            let r = rf as f64;
            let p = l.abs().max(r.abs());
            if p > self.peak {
                self.peak = p;
            }
            let zl = l2.process(l1.process(l));
            let zr = r2.process(r1.process(r));
            self.hop_sum += zl * zl + zr * zr;
            self.hop_count += 1;
            self.total_frames += 1;
            if self.hop_count >= self.hop_len {
                self.hops.push(self.hop_sum / self.hop_count as f64);
                self.hop_sum = 0.0;
                self.hop_count = 0;
            }
        }
    }

    fn finish(mut self) -> LoudnessReport {
        if self.hops.is_empty() && self.hop_count > 0 {
            self.hops.push(self.hop_sum / self.hop_count as f64);
        }
        let duration_sec = self.total_frames as f64 / self.sr.max(1) as f64;
        let peak_db = if self.peak > 1e-9 {
            20.0 * self.peak.log10()
        } else {
            -120.0
        };

        // 400 ms momentary blocks (4 x 100 ms hops with 75% overlap), or shorter fallback for tiny clips.
        let win = self.hops.len().clamp(1, 4);
        let abs_thresh = 10.0_f64.powf((ABS_GATE_LUFS + 0.691) / 10.0);
        let mut block_energies = Vec::with_capacity(self.hops.len());
        let mut abs_sum = 0.0;
        let mut abs_n = 0usize;
        for w in self.hops.windows(win) {
            let e = w.iter().sum::<f64>() / win as f64;
            block_energies.push(e);
            if e > abs_thresh {
                abs_sum += e;
                abs_n += 1;
            }
        }

        let lufs = if abs_n == 0 {
            -120.0
        } else {
            let abs_mean = abs_sum / abs_n as f64;
            let rel_lufs = -0.691 + 10.0 * abs_mean.log10() + REL_GATE_LU;
            let rel_thresh = 10.0_f64.powf((rel_lufs + 0.691) / 10.0);
            let mut rel_sum = 0.0;
            let mut rel_n = 0usize;
            for e in block_energies {
                if e > rel_thresh {
                    rel_sum += e;
                    rel_n += 1;
                }
            }
            if rel_n > 0 {
                -0.691 + 10.0 * (rel_sum / rel_n as f64).log10()
            } else {
                -0.691 + 10.0 * abs_mean.log10()
            }
        };

        let gain_db = if lufs <= -100.0 || peak_db <= -100.0 {
            0.0
        } else {
            let raw = (TARGET_LUFS - lufs).clamp(-MAX_GAIN_DB, MAX_GAIN_DB);
            let peak_cap = PEAK_CEILING_DB - peak_db;
            raw.min(peak_cap).clamp(-MAX_GAIN_DB, MAX_GAIN_DB)
        };

        LoudnessReport {
            lufs,
            peak_db,
            gain_db,
            duration_sec,
        }
    }
}

/// Offline-scans a `.sng` song at `22.05 kHz` using a dedicated `SngPlayer` instance
/// to compute a single static, pumping-free normalization gain (BS.1770 LUFS + peak cap).
pub fn analyze_sng_loudness(
    bytes: &[u8],
    subtune: usize,
    chip_is_6581: [bool; 3],
    multispeed_override: Option<i32>,
    ntsc_override: Option<bool>,
    stereo_mode: u8,
) -> Result<LoudnessReport, SngParseError> {
    let mut player = SngPlayer::new(SCAN_SAMPLE_RATE);
    for (c, &is_6581) in chip_is_6581.iter().enumerate() {
        player.set_chip_is_6581(c, is_6581);
    }
    if let Some(ms) = multispeed_override {
        player.set_multispeed(ms);
    }
    if let Some(ntsc) = ntsc_override {
        player.set_ntsc(ntsc);
    }
    player.set_stereo_mode(stereo_mode);
    let (total_rows, duration_sec) = {
        let meta = player.load_sng(bytes, subtune)?;
        (meta.total_rows, meta.duration_sec)
    };
    player.set_loop(false, 0, total_rows);

    let max_frames = (duration_sec.ceil() as usize + 1)
        .min(MAX_SCAN_SEC)
        .saturating_mul(SCAN_SAMPLE_RATE as usize);
    let mut acc = LoudnessAccumulator::new(SCAN_SAMPLE_RATE);
    let mut out_l = [0.0f32; 1024];
    let mut out_r = [0.0f32; 1024];
    let mut rendered = 0usize;

    while rendered < max_frames {
        let alive = player.render(&mut out_l, &mut out_r);
        acc.push_block(&out_l, &out_r);
        rendered += out_l.len();
        if !alive {
            break;
        }
    }
    Ok(acc.finish())
}

/// Offline-scans a `.sid` (PSID/RSID) song at `22.05 kHz` using a dedicated `SidPlayer` instance
/// to compute a single static, pumping-free normalization gain (BS.1770 LUFS + peak cap).
pub fn analyze_sid_loudness(
    bytes: &[u8],
    subtune: usize,
    chip_is_6581: [bool; 3],
    ntsc_override: Option<bool>,
    stereo_mode: u8,
    duration_sec: f64,
) -> Result<LoudnessReport, SidParseError> {
    let mut player = SidPlayer::new(SCAN_SAMPLE_RATE);
    player.load_sid(bytes, Some(subtune))?;
    for (c, &is_6581) in chip_is_6581.iter().enumerate() {
        player.set_chip_is_6581(c, is_6581);
    }
    if let Some(ntsc) = ntsc_override {
        player.set_ntsc(ntsc);
    }
    player.set_stereo_mode(stereo_mode);
    let scan_sec = if duration_sec.is_finite() { duration_sec.clamp(10.0, 90.0) } else { 90.0 };
    player.set_duration_sec(scan_sec);
    player.set_loop_sec(false, 0.0, 0.0);

    let max_frames = (scan_sec.ceil() as usize + 1).saturating_mul(SCAN_SAMPLE_RATE as usize);
    let mut acc = LoudnessAccumulator::new(SCAN_SAMPLE_RATE);
    let mut out_l = [0.0f32; 1024];
    let mut out_r = [0.0f32; 1024];
    let mut rendered = 0usize;

    while rendered < max_frames {
        let alive = player.render(&mut out_l, &mut out_r);
        acc.push_block(&out_l, &out_r);
        rendered += out_l.len();
        if !alive {
            break;
        }
    }
    Ok(acc.finish())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn k_weight_48k_matches_bs1770_reference_coeffs() {
        let (s1, s2) = bs1770_k_weight(48_000.0);
        assert!((s1.b0 - 1.535_124_859_586_97).abs() < 1e-6);
        assert!((s1.b1 - -2.691_696_189_406_38).abs() < 1e-6);
        assert!((s1.b2 - 1.198_392_810_852_85).abs() < 1e-6);
        assert!((s1.a1 - -1.690_659_293_182_41).abs() < 1e-6);
        assert!((s1.a2 - 0.732_480_774_215_85).abs() < 1e-6);
        assert!((s2.a1 - -1.990_047_454_833_98).abs() < 1e-6);
        assert!((s2.a2 - 0.990_072_250_366_21).abs() < 1e-6);
    }

    #[test]
    fn accumulator_tracks_6db_level_difference() {
        let sr = 48_000u32;
        let render = |amp: f32| {
            let mut acc = LoudnessAccumulator::new(sr);
            let mut buf = [0.0f32; 1024];
            let mut phase = 0.0f64;
            let inc = 2.0 * PI * 1000.0 / sr as f64;
            for _ in 0..48 {
                for s in &mut buf {
                    *s = (phase.sin() as f32) * amp;
                    phase += inc;
                }
                acc.push_block(&buf, &buf);
            }
            acc.finish()
        };
        let loud = render(0.5);
        let quiet = render(0.25);
        assert!(((loud.lufs - quiet.lufs) - 6.02).abs() < 0.1);
        assert!(((loud.peak_db - quiet.peak_db) - 6.02).abs() < 0.1);
        assert!(quiet.gain_db > loud.gain_db);
    }

    #[test]
    fn loudness_of_chiptune_march_is_finite_and_respects_peak_ceiling() {
        let data = include_bytes!("../../../src/ChipForge.Gui/Examples/chiptune_march.sng");
        let r = analyze_sng_loudness(data, 0, [false; 3], None, None, 2).expect("scan sng");
        assert!(r.lufs.is_finite() && r.lufs > -60.0 && r.lufs < 0.0, "lufs={}", r.lufs);
        assert!(r.peak_db.is_finite() && r.peak_db > -40.0 && r.peak_db <= 6.0, "peak={}", r.peak_db);
        assert!(r.peak_db + r.gain_db <= PEAK_CEILING_DB + 1e-4, "must not exceed ceiling: {r:?}");
        assert!(r.duration_sec > 1.0, "duration={}", r.duration_sec);
    }

    #[test]
    fn silent_input_returns_zero_gain_without_nan() {
        let mut acc = LoudnessAccumulator::new(22_050);
        let zeros = [0.0f32; 1024];
        for _ in 0..10 {
            acc.push_block(&zeros, &zeros);
        }
        let r = acc.finish();
        assert_eq!(r.gain_db, 0.0);
        assert!(r.lufs.is_finite() && r.peak_db.is_finite());
    }
}
