use super::*;

#[derive(Clone, Copy)]
pub(crate) enum Log48Map {
    Empty,
    Range(usize, usize, f32),
    Interp(usize, usize, f32),
}

pub(crate) struct DrumBinTables {
    pub(crate) df: f64,
    pub(crate) b_30_0: usize,
    pub(crate) b_30_1: usize,
    pub(crate) b_mh_0: usize,
    pub(crate) b_mh_1: usize,
    pub(crate) b_lo_0: usize,
    pub(crate) b_lo_1: usize,
    pub(crate) b_mid_0: usize,
    pub(crate) b_mid_1: usize,
    pub(crate) b_hi_0: usize,
    pub(crate) b_hi_1: usize,
    pub(crate) b_chat_hf_0: usize,
    pub(crate) b_chat_hf_1: usize,
    pub(crate) b_chat_flat_0: usize,
    pub(crate) b_chat_flat_1: usize,
    pub(crate) erb_ranges: [(usize, usize); 24],
    pub(crate) chatter_band_ranges: [(usize, usize); 8],
    pub(crate) hf5_band_ranges: [(usize, usize); 5],
    pub(crate) log48_maps: [Log48Map; FINE_SPEC_BINS],
}

#[inline]
fn scan_bin_range<F: Fn(f64) -> bool>(n_bins: usize, df: f64, pred: F) -> (usize, usize) {
    let mut first = usize::MAX;
    let mut last_excl = 0usize;
    for b in 0..n_bins {
        let f = (b as f64) * df;
        if pred(f) {
            if first == usize::MAX {
                first = b;
            }
            last_excl = b + 1;
        }
    }
    if first == usize::MAX {
        (0, 0)
    } else {
        (first, last_excl)
    }
}

impl DrumBinTables {
    pub(crate) fn new(sr: u32, fft_len: usize) -> Self {
        let n_bins = fft_len / 2 + 1;
        let df = sr as f64 / fft_len as f64;
        let max_freq = sr as f64 * 0.46;
        let mh_max_freq = max_freq.min(8000.0);

        let (b_30_0, b_30_1) = scan_bin_range(n_bins, df, |f| f >= 30.0 && f <= max_freq);
        let (b_mh_0, b_mh_1) = scan_bin_range(n_bins, df, |f| f >= 400.0 && f <= mh_max_freq);
        let (b_lo_0, b_lo_1) = scan_bin_range(n_bins, df, |f| (25.0..250.0).contains(&f));
        let (b_mid_0, b_mid_1) = scan_bin_range(n_bins, df, |f| (250.0..2000.0).contains(&f));
        let (b_hi_0, b_hi_1) = scan_bin_range(n_bins, df, |f| f >= 2000.0 && f <= max_freq);
        let (b_chat_hf_0, b_chat_hf_1) =
            scan_bin_range(n_bins, df, |f| f >= 1500.0 && f <= max_freq);
        let (b_chat_flat_0, b_chat_flat_1) =
            scan_bin_range(n_bins, df, |f| f >= 400.0 && f <= max_freq);

        let mut erb_ranges = [(0usize, 0usize); 24];
        for bi in 0..24 {
            let lo = ERB_BAND_EDGES[bi];
            let hi = ERB_BAND_EDGES[bi + 1];
            erb_ranges[bi] = scan_bin_range(n_bins, df, |f| f >= lo && f < hi);
        }

        let mut chatter_band_ranges = [(0usize, 0usize); 8];
        for bi in 0..8 {
            let lo = CHATTER_BAND_EDGES[bi];
            let hi = CHATTER_BAND_EDGES[bi + 1];
            chatter_band_ranges[bi] =
                scan_bin_range(n_bins, df, |f| f <= max_freq && f >= lo && f < hi);
        }

        let mut hf5_band_ranges = [(0usize, 0usize); 5];
        for bi in 0..5 {
            let lo = HF5_BAND_EDGES[bi];
            let hi = HF5_BAND_EDGES[bi + 1];
            hf5_band_ranges[bi] =
                scan_bin_range(n_bins, df, |f| f <= max_freq && f >= lo && f < hi);
        }

        let mut log48_maps = [Log48Map::Empty; FINE_SPEC_BINS];
        for (bi, slot) in log48_maps.iter_mut().enumerate() {
            let (f_lo, f_mid, f_hi) = log48_bin_bounds(bi);
            if f_lo > max_freq {
                continue;
            }
            let b0 = ((f_lo / df).ceil() as usize).clamp(1, n_bins.saturating_sub(1));
            let b1 = ((f_hi / df).floor() as usize).clamp(0, n_bins.saturating_sub(1));
            if b1 >= b0 {
                let mut eff_b1 = b0;
                let mut cnt = 0usize;
                for b in b0..=b1 {
                    if (b as f64) * df <= max_freq {
                        eff_b1 = b;
                        cnt += 1;
                    }
                }
                if cnt > 0 {
                    *slot = Log48Map::Range(b0, eff_b1, 1.0 / (cnt as f32));
                }
            } else {
                let b_f = (f_mid / df).clamp(0.0, (n_bins.saturating_sub(1)) as f64);
                let lo_idx = (b_f.floor() as usize).min(n_bins.saturating_sub(1));
                let hi_idx = (lo_idx + 1).min(n_bins.saturating_sub(1));
                let frac = (b_f - lo_idx as f64) as f32;
                *slot = Log48Map::Interp(lo_idx, hi_idx, frac);
            }
        }

        Self {
            df,
            b_30_0,
            b_30_1,
            b_mh_0,
            b_mh_1,
            b_lo_0,
            b_lo_1,
            b_mid_0,
            b_mid_1,
            b_hi_0,
            b_hi_1,
            b_chat_hf_0,
            b_chat_hf_1,
            b_chat_flat_0,
            b_chat_flat_1,
            erb_ranges,
            chatter_band_ranges,
            hf5_band_ranges,
            log48_maps,
        }
    }
}

pub(super) struct DrumFftPlans {
    planner: RealFftPlanner<f32>,
    plans: HashMap<usize, Arc<dyn RealToComplex<f32>>>,
    hann: HashMap<usize, Arc<Vec<f32>>>,
    tables: HashMap<(u32, usize), Arc<DrumBinTables>>,
    in_buf: Vec<f32>,
    out_buf: Vec<Complex<f32>>,
    scratch: Vec<Complex<f32>>,
    pub(super) spec_pow: Vec<f32>,
    chatter_rms: Vec<f32>,
    chatter_active: Vec<bool>,
    chatter_band_fracs: Vec<[f32; 8]>,
    chatter_hf_sqrt: Vec<f32>,
    chatter_flat_vals: Vec<f32>,
}

impl DrumFftPlans {
    fn new() -> Self {
        let mut planner = RealFftPlanner::<f32>::new();
        let mut plans = HashMap::with_capacity(8);
        for &len in &[256usize, 512, 1024, 2048, 4096, 8192] {
            plans.insert(len, planner.plan_fft_forward(len));
        }
        Self {
            planner,
            plans,
            hann: HashMap::with_capacity(16),
            tables: HashMap::with_capacity(16),
            in_buf: Vec::with_capacity(8192),
            out_buf: Vec::with_capacity(4097),
            scratch: Vec::with_capacity(8192),
            spec_pow: Vec::with_capacity(4097),
            chatter_rms: Vec::with_capacity(128),
            chatter_active: Vec::with_capacity(128),
            chatter_band_fracs: Vec::with_capacity(128),
            chatter_hf_sqrt: Vec::with_capacity(128),
            chatter_flat_vals: Vec::with_capacity(128),
        }
    }

    #[inline]
    fn get_plan(&mut self, len: usize) -> Arc<dyn RealToComplex<f32>> {
        if let Some(fft) = self.plans.get(&len) {
            return Arc::clone(fft);
        }
        let fft = self.planner.plan_fft_forward(len);
        if self.plans.len() > 64 {
            self.plans.clear();
        }
        self.plans.insert(len, Arc::clone(&fft));
        fft
    }

    #[inline]
    fn get_hann(&mut self, len: usize) -> Arc<Vec<f32>> {
        if let Some(w) = self.hann.get(&len) {
            return Arc::clone(w);
        }
        let mut w = Vec::with_capacity(len);
        if len <= 1 {
            w.resize(len, 1.0);
        } else {
            let denom = (len - 1) as f32;
            for i in 0..len {
                w.push(0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos());
            }
        }
        let arc = Arc::new(w);
        if self.hann.len() > 64 {
            self.hann.clear();
        }
        self.hann.insert(len, Arc::clone(&arc));
        arc
    }

    #[inline]
    fn get_tables(&mut self, sr: u32, fft_len: usize) -> Arc<DrumBinTables> {
        let key = (sr, fft_len);
        if let Some(t) = self.tables.get(&key) {
            return Arc::clone(t);
        }
        let t = Arc::new(DrumBinTables::new(sr, fft_len));
        if self.tables.len() > 64 {
            self.tables.clear();
        }
        self.tables.insert(key, Arc::clone(&t));
        t
    }

    pub(super) fn run_hann_fft_pow(&mut self, seg: &[f32], fft_len: usize) -> usize {
        let fft = self.get_plan(fft_len);
        let copy_len = seg.len().min(fft_len);
        self.in_buf.resize(fft_len, 0.0);
        if copy_len == 0 {
            self.in_buf[..fft_len].fill(0.0);
        } else if copy_len == 1 {
            self.in_buf[0] = seg[0];
            self.in_buf[1..fft_len].fill(0.0);
        } else {
            let hann = self.get_hann(copy_len);
            for ((dst, &s), &w) in self.in_buf[..copy_len]
                .iter_mut()
                .zip(seg[..copy_len].iter())
                .zip(hann[..copy_len].iter())
            {
                *dst = s * w;
            }
            if copy_len < fft_len {
                self.in_buf[copy_len..fft_len].fill(0.0);
            }
        }
        let n_bins = fft_len / 2 + 1;
        let scr_len = fft.get_scratch_len();
        self.out_buf.resize(n_bins, Complex::new(0.0, 0.0));
        self.scratch.resize(scr_len, Complex::new(0.0, 0.0));
        let _ = fft.process_with_scratch(
            &mut self.in_buf[..fft_len],
            &mut self.out_buf[..n_bins],
            &mut self.scratch[..scr_len],
        );
        self.spec_pow.resize(n_bins, 0.0);
        for (dst, c) in self.spec_pow[..n_bins]
            .iter_mut()
            .zip(self.out_buf[..n_bins].iter())
        {
            *dst = c.re * c.re + c.im * c.im;
        }
        n_bins
    }
}

pub(super) struct DrumTlsBundle {
    pub(super) w_norm: Vec<f32>,
    pub(super) plans: DrumFftPlans,
}

thread_local! {
    pub(super) static DRUM_TLS: RefCell<DrumTlsBundle> = RefCell::new(DrumTlsBundle {
        w_norm: Vec::with_capacity(48000),
        plans: DrumFftPlans::new(),
    });
}

#[inline]
pub(super) fn log48_bin_bounds(bi: usize) -> (f64, f64, f64) {
    let ratio = FINE_F_MAX / FINE_F_MIN;
    let f_lo = FINE_F_MIN * ratio.powf((bi as f64) / (FINE_SPEC_BINS as f64));
    let f_hi = FINE_F_MIN * ratio.powf(((bi + 1) as f64) / (FINE_SPEC_BINS as f64));
    let f_mid = (f_lo * f_hi).sqrt();
    (f_lo, f_mid, f_hi)
}

fn extract_log48_frame_pow_tls(
    plans: &mut DrumFftPlans,
    seg: &[f32],
    sr: u32,
    fft_len: usize,
    need_peak: bool,
) -> ([f32; 48], f32) {
    let n_bins = plans.run_hann_fft_pow(seg, fft_len);
    let tables = plans.get_tables(sr, fft_len);
    let spec_pow = &plans.spec_pow[..n_bins];

    let mut bins = [0.0f32; FINE_SPEC_BINS];
    for bi in 0..FINE_SPEC_BINS {
        match tables.log48_maps[bi] {
            Log48Map::Empty => {}
            Log48Map::Range(b0, b1, inv_cnt) => {
                let mut sum_p = 0.0f32;
                for &p in &spec_pow[b0..=b1] {
                    sum_p += p;
                }
                bins[bi] = sum_p * inv_cnt;
            }
            Log48Map::Interp(lo_idx, hi_idx, frac) => {
                bins[bi] = spec_pow[lo_idx] * (1.0 - frac) + spec_pow[hi_idx] * frac;
            }
        }
    }

    if !need_peak {
        return (bins, 0.0);
    }

    let mut tot_p = 0.0f64;
    let mut p_max = 0.0f32;
    let mut b_peak = 0usize;
    let valid_bins = tables.b_30_1.saturating_sub(tables.b_30_0);
    if valid_bins > 0 {
        for (off, &p) in spec_pow[tables.b_30_0..tables.b_30_1].iter().enumerate() {
            tot_p += (p + 1e-12) as f64;
            if p > p_max {
                p_max = p;
                b_peak = tables.b_30_0 + off;
            }
        }
    }

    let thresh = (p_max * 1e-3).max(1e-12);
    let mut log_sum = 0.0f64;
    let mut lin_sum = 0.0f64;
    let mut act_cnt = 0usize;
    if valid_bins > 0 {
        for &p in &spec_pow[tables.b_30_0..tables.b_30_1] {
            let pv = p + 1e-12;
            if pv >= thresh {
                log_sum += (pv as f64).ln();
                lin_sum += pv as f64;
                act_cnt += 1;
            }
        }
    }
    let flatness = if act_cnt >= 4 {
        let gmean = (log_sum / act_cnt as f64).exp();
        let amean = (lin_sum / act_cnt as f64).max(1e-12);
        (gmean / amean).clamp(0.0, 1.0) as f32
    } else {
        1.0
    };
    let mean_p = (tot_p / (valid_bins.max(1) as f64)) as f32;
    let crest_ratio = p_max / mean_p.max(1e-12);
    let max_freq = sr as f64 * 0.46;

    let peak_hz = if flatness < 0.28 && crest_ratio > 15.0 && b_peak >= 1 && p_max > 1e-9 {
        let b_interp = if b_peak + 1 < n_bins {
            let y0 = (spec_pow[b_peak - 1] + 1e-12).ln() as f64;
            let y1 = (spec_pow[b_peak] + 1e-12).ln() as f64;
            let y2 = (spec_pow[b_peak + 1] + 1e-12).ln() as f64;
            let denom_p = y0 - 2.0 * y1 + y2;
            if denom_p.abs() > 1e-9 {
                let delta = (0.5 * (y0 - y2) / denom_p).clamp(-0.5, 0.5);
                (b_peak as f64) + delta
            } else {
                b_peak as f64
            }
        } else {
            b_peak as f64
        };
        (b_interp * tables.df).clamp(30.0, max_freq) as f32
    } else {
        0.0
    };

    (bins, peak_hz)
}

pub fn compute_drum_diff_compass(ref_wav: &[f32], cand_wav: &[f32], sr: u32) -> DiffSpecCompass {
    let n = ref_wav
        .len()
        .min(cand_wav.len())
        .min(((1.0 * sr as f64).round() as usize).max(256));
    let neutral = DiffSpecCompass {
        pitch_shift_st: 0.0,
        pitch_slope_err_st: 0.0,
        hf_bias_db: 0.0,
        lf_bias_db: 0.0,
        early_bias_db: 0.0,
        tail_bias_db: 0.0,
        blue_island: BlueIsland {
            f_hz: 1000.0,
            t_start_frac: 0.0,
            t_end_frac: 0.25,
            deficit_db: 0.0,
        },
    };
    if n < 128 || sr < 8000 {
        return neutral;
    }

    let r_peak = ref_wav[..n].iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    let c_peak = cand_wav[..n].iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    if r_peak < 1e-6 {
        return neutral;
    }

    let inv_r = 1.0 / r_peak;
    let inv_c = if c_peak > 1e-6 { 1.0 / c_peak } else { 0.0 };
    let r_norm: Vec<f32> = ref_wav[..n].iter().map(|&v| v * inv_r).collect();
    let c_norm: Vec<f32> = cand_wav[..n].iter().map(|&v| v * inv_c).collect();

    let win_len = (n / 4).clamp(512, 4096);
    let fft_len = win_len.next_power_of_two().clamp(1024, 4096);
    let half_w = win_len / 2;

    let mut r_pow = [[0.0f32; FINE_SPEC_BINS]; 8];
    let mut c_pow = [[0.0f32; FINE_SPEC_BINS]; 8];
    let mut r_f_peak = [0.0f32; 8];
    let mut c_f_peak = [0.0f32; 8];
    let mut r_frame_rms = [0.0f32; 8];
    let mut r_max_p = 1e-12f32;
    let mut c_max_p = 1e-12f32;
    let mut r_max_rms = 0.0f32;
    let mut frame_center_sec = [0.0f32; 8];

    DRUM_TLS.with(|cell| {
        let mut guard = cell.borrow_mut();
        let plans = &mut guard.plans;
        for t in 0..8 {
            let center = (((t as f64) + 0.5) * (n as f64) / 8.0).round() as usize;
            frame_center_sec[t] = center as f32 / (sr as f32);
            let s0 = center.saturating_sub(half_w).min(n.saturating_sub(1));
            let s1 = (s0 + win_len).min(n);
            if s1 <= s0 + 16 {
                continue;
            }
            let mut sum_sq = 0.0f32;
            for &v in &r_norm[s0..s1] {
                sum_sq += v * v;
            }
            let r = (sum_sq / ((s1 - s0) as f32) + 1e-12).sqrt();
            r_frame_rms[t] = r;
            if r > r_max_rms {
                r_max_rms = r;
            }
            let (rp, rf) = extract_log48_frame_pow_tls(plans, &r_norm[s0..s1], sr, fft_len, true);
            let (cp, cf) = extract_log48_frame_pow_tls(plans, &c_norm[s0..s1], sr, fft_len, true);
            r_pow[t] = rp;
            c_pow[t] = cp;
            r_f_peak[t] = rf;
            c_f_peak[t] = cf;
            for bi in 0..FINE_SPEC_BINS {
                if rp[bi] > r_max_p {
                    r_max_p = rp[bi];
                }
                if cp[bi] > c_max_p {
                    c_max_p = cp[bi];
                }
            }
        }
    });

    let r_max_db = 10.0 * (r_max_p + 1e-10).log10();
    let c_max_db = if c_peak > 1e-6 {
        10.0 * (c_max_p + 1e-10).log10()
    } else {
        0.0
    };

    let mut r_db = [[-60.0f32; FINE_SPEC_BINS]; 8];
    let mut c_db = [[-60.0f32; FINE_SPEC_BINS]; 8];
    let mut diff = [[0.0f32; FINE_SPEC_BINS]; 8];

    let mut hf_sum = 0.0f32;
    let mut hf_cnt = 0usize;
    let mut lf_sum = 0.0f32;
    let mut lf_cnt = 0usize;
    let mut early_sum = 0.0f32;
    let mut early_cnt = 0usize;
    let mut tail_sum = 0.0f32;
    let mut tail_cnt = 0usize;

    let mut f_mids = [0.0f32; FINE_SPEC_BINS];
    for (bi, slot) in f_mids.iter_mut().enumerate() {
        *slot = log48_bin_bounds(bi).1 as f32;
    }

    for t in 0..8 {
        let tc = frame_center_sec[t];
        let is_early = tc <= 0.080 || t == 0;
        let is_tail = tc >= 0.200 || (frame_center_sec[7] < 0.220 && t >= 5);
        for bi in 0..FINE_SPEC_BINS {
            let rd = (10.0 * (r_pow[t][bi] + 1e-10).log10() - r_max_db).clamp(-60.0, 0.0);
            let cd = if c_peak > 1e-6 {
                (10.0 * (c_pow[t][bi] + 1e-10).log10() - c_max_db).clamp(-60.0, 0.0)
            } else {
                -60.0
            };
            r_db[t][bi] = rd;
            c_db[t][bi] = cd;
            if rd < -50.0 && cd < -50.0 {
                diff[t][bi] = 0.0;
                continue;
            }
            let d = (cd - rd).clamp(-30.0, 30.0);
            diff[t][bi] = d;
            let fm = f_mids[bi];
            if fm > 2000.0 {
                hf_sum += d;
                hf_cnt += 1;
            } else if fm < 300.0 {
                lf_sum += d;
                lf_cnt += 1;
            }
            if is_early {
                early_sum += d;
                early_cnt += 1;
            }
            if is_tail {
                tail_sum += d;
                tail_cnt += 1;
            }
        }
    }

    let r_act_thresh = (0.06 * r_max_rms).max(0.015);
    let mut st_diffs: Vec<f32> = Vec::with_capacity(8);
    let mut ref_tonal: Vec<(usize, f32)> = Vec::with_capacity(8);
    let mut cand_tonal: Vec<(usize, f32)> = Vec::with_capacity(8);
    for t in 0..8 {
        if r_frame_rms[t] > r_act_thresh && r_f_peak[t] > 0.0 {
            ref_tonal.push((t, 12.0 * (r_f_peak[t] / 440.0).log2()));
            if c_f_peak[t] > 0.0 {
                st_diffs.push(12.0 * (r_f_peak[t] / c_f_peak[t]).log2());
            }
        }
        if c_f_peak[t] > 0.0 {
            cand_tonal.push((t, 12.0 * (c_f_peak[t] / 440.0).log2()));
        }
    }
    let pitch_shift_st = if !st_diffs.is_empty() {
        st_diffs.sort_by(|a, b| a.total_cmp(b));
        st_diffs[st_diffs.len() / 2]
    } else {
        0.0
    };
    let pitch_slope_err_st = if ref_tonal.len() >= 2 && cand_tonal.len() >= 2 {
        let trend = |pts: &[(usize, f32)]| -> f32 {
            let n_p = pts.len();
            let k = (n_p / 2).max(1);
            let early = pts[..k].iter().map(|&(_, s)| s).sum::<f32>() / (k as f32);
            let late_slice = &pts[n_p - k..];
            let late = late_slice.iter().map(|&(_, s)| s).sum::<f32>() / (late_slice.len() as f32);
            late - early
        };
        trend(&ref_tonal) - trend(&cand_tonal)
    } else {
        0.0
    };

    // Contiguous Blue Island (SF2 >> SID deficit) detection
    let mut deficit = [[0.0f32; FINE_SPEC_BINS]; 8];
    let mut best_box = 0.0f32;
    let mut seed_t = 0usize;
    let mut seed_b = 18usize;
    for t in 0..8 {
        for bi in 0..FINE_SPEC_BINS {
            if r_db[t][bi] > -42.0 && diff[t][bi] < -3.0 {
                deficit[t][bi] = -diff[t][bi];
            }
        }
    }
    for t in 0..8 {
        for bi in 0..FINE_SPEC_BINS {
            if deficit[t][bi] <= 0.0 {
                continue;
            }
            let mut box_sum = 0.0f32;
            let t1 = (t + 1).min(7);
            let b0 = bi.saturating_sub(1);
            let b1 = (bi + 1).min(FINE_SPEC_BINS - 1);
            for row_def in &deficit[t..=t1] {
                for &val in &row_def[b0..=b1] {
                    box_sum += val;
                }
            }
            if box_sum > best_box {
                best_box = box_sum;
                seed_t = t;
                seed_b = bi;
            }
        }
    }

    let blue_island = if best_box > 0.0 {
        let min_cell = (0.35 * deficit[seed_t][seed_b]).max(3.5);
        let mut vis = [[false; FINE_SPEC_BINS]; 8];
        let mut q = VecDeque::new();
        vis[seed_t][seed_b] = true;
        q.push_back((seed_t, seed_b));
        let mut w_sum = 0.0f64;
        let mut logf_sum = 0.0f64;
        let mut max_def = 0.0f32;
        let mut min_t = seed_t;
        let mut max_t = seed_t;
        while let Some((ct, cb)) = q.pop_front() {
            let w = deficit[ct][cb];
            if w > max_def {
                max_def = w;
            }
            w_sum += w as f64;
            logf_sum += (w as f64) * (f_mids[cb] as f64).ln();
            if ct < min_t {
                min_t = ct;
            }
            if ct > max_t {
                max_t = ct;
            }
            let nbrs = [
                (ct.wrapping_sub(1), cb, ct > 0),
                (ct + 1, cb, ct + 1 < 8),
                (ct, cb.wrapping_sub(1), cb > 0),
                (ct, cb + 1, cb + 1 < FINE_SPEC_BINS),
            ];
            for (nt, nb, ok) in nbrs {
                if ok && !vis[nt][nb] && deficit[nt][nb] >= min_cell {
                    vis[nt][nb] = true;
                    q.push_back((nt, nb));
                }
            }
        }
        let f_hz = if w_sum > 0.0 {
            (logf_sum / w_sum).exp().clamp(40.0, 12000.0) as f32
        } else {
            f_mids[seed_b]
        };
        BlueIsland {
            f_hz,
            t_start_frac: (min_t as f32) / 8.0,
            t_end_frac: ((max_t + 1) as f32) / 8.0,
            deficit_db: max_def,
        }
    } else {
        neutral.blue_island
    };

    DiffSpecCompass {
        pitch_shift_st,
        pitch_slope_err_st,
        hf_bias_db: if hf_cnt > 0 { hf_sum / hf_cnt as f32 } else { 0.0 },
        lf_bias_db: if lf_cnt > 0 { lf_sum / lf_cnt as f32 } else { 0.0 },
        early_bias_db: if early_cnt > 0 { early_sum / early_cnt as f32 } else { 0.0 },
        tail_bias_db: if tail_cnt > 0 { tail_sum / tail_cnt as f32 } else { 0.0 },
        blue_island,
    }
}

fn window_spec_stats_tls(
    plans: &mut DrumFftPlans,
    w_norm: &[f32],
    sr: u32,
    s0_ms: f64,
    s1_ms: f64,
) -> ([f32; 24], f32, f32, f32) {
    let n = w_norm.len();
    let i0 = ((s0_ms * 1e-3 * sr as f64).round() as usize).min(n);
    let i1 = ((s1_ms * 1e-3 * sr as f64).round() as usize).min(n);
    let raw_len = i1.saturating_sub(i0);
    let eff_len = if raw_len < 64 { 256usize } else { raw_len };
    let fft_len = eff_len.next_power_of_two().clamp(256, 8192);
    let copy_len = raw_len.min(fft_len);

    let n_bins = plans.run_hann_fft_pow(&w_norm[i0..i0 + copy_len], fft_len);
    let tables = plans.get_tables(sr, fft_len);
    let spec_pow = &plans.spec_pow[..n_bins];

    let mut erb_e = [0.0f32; 24];
    for bi in 0..24 {
        let (b0, b1) = tables.erb_ranges[bi];
        if b1 > b0 {
            let mut sum_p = 0.0f32;
            for &p in &spec_pow[b0..b1] {
                sum_p += p;
            }
            erb_e[bi] = sum_p / ((b1 - b0) as f32);
        }
    }

    let mut erb_db = [0.0f32; 24];
    let mut max_db = f32::NEG_INFINITY;
    for bi in 0..24 {
        let db = 10.0 * (erb_e[bi] + 1e-10).log10();
        erb_db[bi] = db;
        if db > max_db {
            max_db = db;
        }
    }
    for val in &mut erb_db {
        *val = (*val - max_db).clamp(-48.0, 0.0);
    }

    let mut tot_p = 0.0f64;
    let mut sum_bp = 0.0f64;
    let mut p_max = 0.0f32;
    if tables.b_30_1 > tables.b_30_0 {
        for (off, &p) in spec_pow[tables.b_30_0..tables.b_30_1].iter().enumerate() {
            let pv = p + 1e-12;
            if pv > p_max {
                p_max = pv;
            }
            tot_p += pv as f64;
            sum_bp += ((tables.b_30_0 + off) as f64) * (pv as f64);
        }
    }
    let centroid = ((sum_bp * tables.df) / tot_p.max(1e-12)) as f32;

    let mh_cnt = tables.b_mh_1.saturating_sub(tables.b_mh_0);
    let crest = if mh_cnt >= 4 {
        let mut mh_sum = 0.0f64;
        let mut mh_max = 0.0f32;
        for &raw_p in &spec_pow[tables.b_mh_0..tables.b_mh_1] {
            if raw_p > mh_max {
                mh_max = raw_p;
            }
            mh_sum += raw_p as f64;
        }
        if mh_sum > 1e-12 {
            let mh_mean = (mh_sum / mh_cnt as f64) as f32;
            ((mh_max / mh_mean.max(1e-12)).max(1.0)).log10()
        } else {
            0.0
        }
    } else {
        0.0
    };

    let thresh = (p_max * 1e-3).max(1e-12);
    let mut log_sum = 0.0f64;
    let mut lin_sum = 0.0f64;
    let mut act_cnt = 0usize;
    if tables.b_30_1 > tables.b_30_0 {
        for &p in &spec_pow[tables.b_30_0..tables.b_30_1] {
            let pv = p + 1e-12;
            if pv >= thresh {
                log_sum += (pv as f64).ln();
                lin_sum += pv as f64;
                act_cnt += 1;
            }
        }
    }
    let flatness = if act_cnt >= 4 {
        let gmean = (log_sum / act_cnt as f64).exp();
        let amean = (lin_sum / act_cnt as f64).max(1e-12);
        (gmean / amean).clamp(0.0, 1.0) as f32
    } else {
        0.0
    };

    (erb_db, centroid, flatness, crest)
}

fn compute_chatter_metrics_tls(plans: &mut DrumFftPlans, w_norm: &[f32], sr: u32) -> (f32, f32) {
    let n = w_norm.len();
    let hop10 = ((0.010 * sr as f64).round() as usize).max(1);
    let n_frames = n / hop10;
    if n_frames < 5 {
        return (0.0, 0.0);
    }

    plans.chatter_rms.resize(n_frames, 0.0);
    let mut max_rms = 0.0f32;
    for (fi, dst) in plans.chatter_rms.iter_mut().take(n_frames).enumerate() {
        let s0 = fi * hop10;
        let s1 = s0 + hop10;
        let mut sum_sq = 0.0f32;
        for &v in &w_norm[s0..s1] {
            sum_sq += v * v;
        }
        let r = (sum_sq / (hop10 as f32) + 1e-12).sqrt();
        *dst = r;
        if r > max_rms {
            max_rms = r;
        }
    }
    if max_rms <= 1e-6 {
        return (0.0, 0.0);
    }

    let active_thresh = 0.08 * max_rms;
    let win_len = hop10.next_power_of_two().clamp(256, 1024);
    let tables = plans.get_tables(sr, win_len);

    plans.chatter_active.resize(n_frames, false);
    plans.chatter_active[..n_frames].fill(false);
    plans.chatter_band_fracs.resize(n_frames, [0.0f32; 8]);
    plans.chatter_hf_sqrt.resize(n_frames, 0.0);
    plans.chatter_flat_vals.resize(n_frames, 0.0);
    let mut max_hf_sqrt = 0.0f32;

    for fi in 3..n_frames {
        if plans.chatter_rms[fi] <= active_thresh {
            continue;
        }
        plans.chatter_active[fi] = true;
        let s0 = fi * hop10;
        let n_bins = plans.run_hann_fft_pow(&w_norm[s0..s0 + hop10], win_len);
        let spec_pow = &plans.spec_pow[..n_bins];

        let mut band_e = [0.0f32; 8];
        let mut tot_e = 0.0f32;
        for bi in 0..8 {
            let (b0, b1) = tables.chatter_band_ranges[bi];
            if b1 > b0 {
                let mut sum_b = 0.0f32;
                for &p in &spec_pow[b0..b1] {
                    sum_b += p;
                }
                band_e[bi] = sum_b;
                tot_e += sum_b;
            }
        }
        let inv_tot = 1.0 / tot_e.max(1e-12);
        for bi in 0..8 {
            plans.chatter_band_fracs[fi][bi] = band_e[bi] * inv_tot;
        }

        let mut hf_e = 0.0f32;
        if tables.b_chat_hf_1 > tables.b_chat_hf_0 {
            for &p in &spec_pow[tables.b_chat_hf_0..tables.b_chat_hf_1] {
                hf_e += p;
            }
        }
        let hs = hf_e.sqrt();
        plans.chatter_hf_sqrt[fi] = hs;
        if hs > max_hf_sqrt {
            max_hf_sqrt = hs;
        }

        let mut flat_max_p = 0.0f32;
        if tables.b_chat_flat_1 > tables.b_chat_flat_0 {
            for &p in &spec_pow[tables.b_chat_flat_0..tables.b_chat_flat_1] {
                if p > flat_max_p {
                    flat_max_p = p;
                }
            }
        }
        let flat_thresh = (flat_max_p * 1e-3).max(1e-12);
        let mut log_sum = 0.0f64;
        let mut lin_sum = 0.0f64;
        let mut flat_cnt = 0usize;
        if tables.b_chat_flat_1 > tables.b_chat_flat_0 {
            for &p_raw in &spec_pow[tables.b_chat_flat_0..tables.b_chat_flat_1] {
                let p = p_raw + 1e-12;
                if p >= flat_thresh {
                    log_sum += (p as f64).ln();
                    lin_sum += p as f64;
                    flat_cnt += 1;
                }
            }
        }
        plans.chatter_flat_vals[fi] = if flat_cnt >= 4 {
            let gmean = (log_sum / flat_cnt as f64).exp();
            let amean = (lin_sum / flat_cnt as f64).max(1e-12);
            (gmean / amean).clamp(0.0, 1.0) as f32
        } else {
            0.0
        };
    }

    let mut am_sum = 0.0f32;
    let mut am_max = 0.0f32;
    let mut am_cnt = 0usize;
    let mut hf_sum = 0.0f32;
    let mut hf_max = 0.0f32;
    let mut pair_cnt = 0usize;

    for fi in 4..n_frames {
        if plans.chatter_active[fi] || plans.chatter_active[fi - 1] {
            let am_jump = (plans.chatter_rms[fi] - plans.chatter_rms[fi - 1]).abs() / max_rms;
            am_sum += am_jump;
            if am_jump > am_max {
                am_max = am_jump;
            }
            am_cnt += 1;
        }
        if !(plans.chatter_active[fi] && plans.chatter_active[fi - 1]) {
            continue;
        }

        let mut flux = 0.0f32;
        for bi in 0..8 {
            flux += (plans.chatter_band_fracs[fi][bi] - plans.chatter_band_fracs[fi - 1][bi]).abs();
        }
        flux *= 0.5;
        let hf_jump = if max_hf_sqrt > 1e-6 {
            (plans.chatter_hf_sqrt[fi] - plans.chatter_hf_sqrt[fi - 1]).abs() / max_hf_sqrt
        } else {
            0.0
        };
        let flat_jump = (plans.chatter_flat_vals[fi] - plans.chatter_flat_vals[fi - 1]).abs();
        let hf_step = 0.50 * flux + 0.35 * hf_jump + 0.35 * flat_jump;

        hf_sum += hf_step;
        if hf_step > hf_max {
            hf_max = hf_step;
        }
        pair_cnt += 1;
    }

    let am_chatter = if am_cnt == 0 {
        0.0
    } else {
        am_sum / (am_cnt as f32) + am_max
    };
    let hf_chatter = if pair_cnt == 0 {
        0.0
    } else {
        hf_sum / (pair_cnt as f32) + hf_max
    };
    (am_chatter, hf_chatter)
}

/// 5 ms sub-frame HF (>= 400 Hz) spectral chatter and 20th-percentile short-frame flatness.
/// Eliminates the 10 ms Nyquist-aliasing blind spot for 4x-multispeed (200 Hz) 2-step WT loops
/// and catches tonal bursts averaged out by the 130 ms body window, while gating on >= 5% HF
/// energy keeps low-frequency kicks unaffected.
fn compute_hf5_metrics_tls(plans: &mut DrumFftPlans, w_norm: &[f32], sr: u32) -> (f32, f32) {
    let n = w_norm.len();
    let hop5 = ((0.005 * sr as f64).round() as usize).max(1);
    let n_frames = (n / hop5).min(DRUM_MAX_HF5_FRAMES);
    if n_frames <= 7 {
        return (0.0, 0.0);
    }

    let mut rms = [0.0f32; DRUM_MAX_HF5_FRAMES];
    let mut max_rms = 0.0f32;
    for (fi, dst) in rms.iter_mut().take(n_frames).enumerate() {
        let s0 = fi * hop5;
        let s1 = s0 + hop5;
        let mut sum_sq = 0.0f32;
        for &v in &w_norm[s0..s1] {
            sum_sq += v * v;
        }
        let r = (sum_sq / (hop5 as f32) + 1e-12).sqrt();
        *dst = r;
        if r > max_rms {
            max_rms = r;
        }
    }
    if max_rms <= 1e-6 {
        return (0.0, 0.0);
    }

    let active_thresh = 0.08 * max_rms;
    let win_len = hop5.next_power_of_two().clamp(256, 1024);
    let tables = plans.get_tables(sr, win_len);

    let mut active_w = [0.0f32; DRUM_MAX_HF5_FRAMES];
    let mut bfracs = [[0.0f32; 5]; DRUM_MAX_HF5_FRAMES];
    let mut hf_sqrt = [0.0f32; DRUM_MAX_HF5_FRAMES];
    let mut flat_vals = [0.0f32; DRUM_MAX_HF5_FRAMES];
    let mut max_hf_sqrt = 0.0f32;

    for fi in 6..n_frames {
        if rms[fi] <= active_thresh {
            continue;
        }
        let s0 = fi * hop5;
        let n_bins = plans.run_hann_fft_pow(&w_norm[s0..s0 + hop5], win_len);
        let spec_pow = &plans.spec_pow[..n_bins];

        let mut tot_all = 0.0f32;
        for &p in &spec_pow[1..n_bins] {
            tot_all += p;
        }

        let mut band_e = [0.0f32; 5];
        let mut tot_hf = 0.0f32;
        for bi in 0..5 {
            let (b0, b1) = tables.hf5_band_ranges[bi];
            if b1 > b0 {
                let mut sum_b = 0.0f32;
                for &p in &spec_pow[b0..b1] {
                    sum_b += p;
                }
                band_e[bi] = sum_b;
                tot_hf += sum_b;
            }
        }
        let hf_w = if tot_hf.is_finite() && tot_all.is_finite() {
            ((tot_hf / (tot_all + 1e-12) - 0.03) / 0.05).clamp(0.0, 1.0)
        } else {
            0.0
        };
        if hf_w <= 0.0 {
            continue;
        }

        active_w[fi] = hf_w;
        let inv_tot = 1.0 / tot_hf.max(1e-12);
        for bi in 0..5 {
            bfracs[fi][bi] = band_e[bi] * inv_tot;
        }

        let mut hf_e = 0.0f32;
        if tables.b_chat_hf_1 > tables.b_chat_hf_0 {
            for &p in &spec_pow[tables.b_chat_hf_0..tables.b_chat_hf_1] {
                hf_e += p;
            }
        }
        let hs = hf_e.sqrt();
        hf_sqrt[fi] = hs;
        if hs > max_hf_sqrt {
            max_hf_sqrt = hs;
        }

        let mut raw_lin_sum = 0.0f64;
        let mut flat_cnt = 0usize;
        if tables.b_chat_flat_1 > tables.b_chat_flat_0 {
            for &p_raw in &spec_pow[tables.b_chat_flat_0..tables.b_chat_flat_1] {
                raw_lin_sum += p_raw as f64;
                flat_cnt += 1;
            }
        }
        flat_vals[fi] = if flat_cnt >= 4 {
            let eps = ((raw_lin_sum / flat_cnt as f64) * 1e-3).max(1e-12);
            let mut log_sum = 0.0f64;
            let mut lin_sum = 0.0f64;
            for &p_raw in &spec_pow[tables.b_chat_flat_0..tables.b_chat_flat_1] {
                let p = p_raw as f64 + eps;
                log_sum += p.ln();
                lin_sum += p;
            }
            let gmean = (log_sum / flat_cnt as f64).exp();
            let amean = (lin_sum / flat_cnt as f64).max(1e-12);
            let raw_f = gmean / amean;
            if raw_f.is_finite() {
                raw_f.clamp(0.0, 1.0) as f32
            } else {
                0.0
            }
        } else {
            0.0
        };
    }

    let mut hf_sum = 0.0f32;
    let mut hf_max = 0.0f32;
    let mut pair_w_sum = 0.0f32;
    let mut sorted_flats = [0.0f32; DRUM_MAX_HF5_FRAMES];
    let mut sorted_w = [0.0f32; DRUM_MAX_HF5_FRAMES];
    let mut act_cnt = 0usize;
    let mut total_w = 0.0f32;

    for fi in 6..n_frames {
        let w1 = active_w[fi];
        if w1 > 0.0 {
            let v = flat_vals[fi];
            let mut j = act_cnt;
            while j > 0 && sorted_flats[j - 1] > v {
                sorted_flats[j] = sorted_flats[j - 1];
                sorted_w[j] = sorted_w[j - 1];
                j -= 1;
            }
            sorted_flats[j] = v;
            sorted_w[j] = w1;
            act_cnt += 1;
            total_w += w1;
        }
        if fi >= 7 && w1 > 0.0 && active_w[fi - 1] > 0.0 {
            let pair_w = w1.min(active_w[fi - 1]);
            let mut flux = 0.0f32;
            for bi in 0..5 {
                flux += (bfracs[fi][bi] - bfracs[fi - 1][bi]).abs();
            }
            flux *= 0.5;
            let hf_jump = if max_hf_sqrt > 1e-6 {
                (hf_sqrt[fi] - hf_sqrt[fi - 1]).abs() / max_hf_sqrt
            } else {
                0.0
            };
            let flat_jump = (flat_vals[fi] - flat_vals[fi - 1]).abs();
            let hf_step = 0.50 * flux + 0.35 * hf_jump + 0.35 * flat_jump;
            hf_sum += pair_w * hf_step;
            let w_step = pair_w * hf_step;
            if w_step > hf_max {
                hf_max = w_step;
            }
            pair_w_sum += pair_w;
        }
    }

    let hf5_chatter = if pair_w_sum <= 0.0 {
        0.0
    } else {
        hf_sum / pair_w_sum + hf_max
    };
    let short_flat_p20 = if act_cnt >= 4 && total_w > 0.0 {
        let target = 0.20 * total_w;
        let mut cum = 0.0f32;
        let mut out = sorted_flats[act_cnt - 1];
        for k in 0..act_cnt {
            cum += sorted_w[k];
            if cum >= target {
                out = sorted_flats[k];
                break;
            }
        }
        out
    } else {
        0.0
    };
    (hf5_chatter, short_flat_p20)
}

fn periodic_peak_ratio_tls(
    plans: &mut DrumFftPlans,
    vals: &[f32],
    b_lo: usize,
    b_hi: usize,
) -> f32 {
    let act_n = vals.len();
    if act_n < 16 {
        return 0.0;
    }
    let n_f = act_n as f64;
    let mean_t = 0.5 * (n_f - 1.0);
    let mut sum_y = 0.0f64;
    let mut sum_ay = 0.0f64;
    for &v in vals {
        let y = v as f64;
        sum_y += y;
        sum_ay += y.abs();
    }
    let mean_y = sum_y / n_f;
    let mean_dc = sum_ay / n_f;
    let (mut num, mut den) = (0.0f64, 0.0f64);
    for (i, &v) in vals.iter().enumerate() {
        let dt = (i as f64) - mean_t;
        num += dt * ((v as f64) - mean_y);
        den += dt * dt;
    }
    let slope = if den > 1e-12 { num / den } else { 0.0 };
    let intercept = mean_y - slope * mean_t;

    let mut det = [0.0f32; 192];
    let mut sum_det2 = 0.0f64;
    for (i, &v) in vals.iter().enumerate() {
        let d = (v as f64) - (intercept + slope * (i as f64));
        sum_det2 += d * d;
        det[i] = d as f32;
    }
    let rms_ac = (sum_det2 / n_f).sqrt();
    let depth = (rms_ac / (mean_dc + 0.05)).clamp(0.0, 1.0) as f32;
    if depth <= 0.0 {
        return 0.0;
    }

    let n_bins = plans.run_hann_fft_pow(&det[..act_n], 256);
    let spec_pow = &plans.spec_pow[..n_bins];
    let mut tot_p = 0.0f32;
    let mut max_band_p = 0.0f32;
    for (b, &p) in spec_pow.iter().enumerate().take(128).skip(1) {
        tot_p += p;
        if b >= b_lo && b <= b_hi && p > max_band_p {
            max_band_p = p;
        }
    }
    if tot_p < 1e-12 {
        return 0.0;
    }
    ((max_band_p / tot_p).sqrt() * depth).clamp(0.0, 1.0)
}

fn compute_fine_mod_ring_tls(plans: &mut DrumFftPlans, w_norm: &[f32], sr: u32) -> f32 {
    let n = w_norm.len();
    let start_s = ((0.030 * sr as f64).round() as usize).min(n);
    let end_s = ((0.420 * sr as f64).round() as usize).min(n);
    let hop2 = ((0.002 * sr as f64).round() as usize).max(16);
    let n_f = (end_s.saturating_sub(start_s) / hop2).min(192);
    if n_f < 16 {
        return 0.0;
    }
    let mut rms = [0.0f32; 192];
    let mut hf_tilt = [0.0f32; 192];
    for i in 0..n_f {
        let s0 = start_s + i * hop2;
        let s1 = (s0 + hop2).min(end_s);
        let len = s1 - s0;
        let mut sum_sq = 0.0f32;
        let mut sum_diff_sq = 0.0f32;
        if len > 0 {
            let v0 = w_norm[s0];
            sum_sq += v0 * v0;
            for k in (s0 + 1)..s1 {
                let v1 = w_norm[k];
                let d = v1 - w_norm[k - 1];
                sum_sq += v1 * v1;
                sum_diff_sq += d * d;
            }
        }
        rms[i] = if len > 0 {
            (sum_sq / (len as f32)).sqrt()
        } else {
            0.0
        };
        hf_tilt[i] = if sum_sq > 1e-12 {
            (sum_diff_sq / (2.0 * sum_sq)).clamp(0.0, 2.0)
        } else {
            0.0
        };
    }
    let mut act_n = 0usize;
    for i in (0..n_f).rev() {
        if rms[i] >= 0.03 {
            act_n = i + 1;
            break;
        }
    }
    if act_n < 16 {
        return 0.0;
    }
    let fs_hop = sr as f32 / hop2 as f32;
    let b_lo = ((20.0 * 256.0 / fs_hop).ceil() as usize).max(2);
    let b_hi = ((180.0 * 256.0 / fs_hop).floor() as usize).min(126);
    let r_rms = periodic_peak_ratio_tls(plans, &rms[..act_n], b_lo, b_hi);
    let r_hf = periodic_peak_ratio_tls(plans, &hf_tilt[..act_n], b_lo, b_hi);
    r_rms.max(r_hf)
}

pub fn compute_drum_audio_features(wav: &[f32], sr: u32) -> DrumAudioFeatures {
    let n = wav.len();
    let peak = wav.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
    if peak < 1e-6 || n < 64 {
        return DrumAudioFeatures {
            peak: 0.0,
            erb_trans: [0.0; 24],
            erb_body: [0.0; 24],
            erb_tail: [0.0; 24],
            fine_spec_db: [0.0; FINE_SPEC_BINS],
            env_curve: [0.0; 20],
            far_tail_curve: None,
            centroid_trans: 1000.0,
            centroid_body: 500.0,
            flatness_trans: 0.5,
            flatness_body: 0.5,
            crest_trans: 1.0,
            crest_body: 1.0,
            band_ratios: [0.33, 0.34, 0.33],
            decay_ratio: 0.0,
            am_chatter: 0.0,
            hf_band_chatter: 0.0,
            hf5_chatter: 0.0,
            short_flat_p20: 0.0,
            fine_mod_ring: 0.0,
            f0_curve: [0.0; 8],
            centroid_curve: [0.0; 8],
        };
    }

    let inv_peak = 1.0 / peak;
    DRUM_TLS.with(|cell| {
        let mut guard = cell.borrow_mut();
        let DrumTlsBundle {
            ref mut w_norm,
            ref mut plans,
        } = *guard;
        w_norm.resize(n, 0.0);
        for (dst, &v) in w_norm[..n].iter_mut().zip(wav.iter()) {
            *dst = v * inv_peak;
        }
        let w = &w_norm[..n];

        let (erb_trans, centroid_trans, flatness_trans, crest_trans) =
            window_spec_stats_tls(plans, w, sr, 0.0, 42.0);
        let (erb_body, centroid_body, flatness_body, crest_body) =
            window_spec_stats_tls(plans, w, sr, 35.0, 165.0);
        let (erb_tail, _, _, _) = window_spec_stats_tls(plans, w, sr, 155.0, 380.0);

        // 3-band energy ratios (low < 250 Hz, mid 250..2000 Hz, high > 2000 Hz) over 0..165 ms
        let i_end_165 = ((0.165 * sr as f64).round() as usize).min(n);
        let seg_take = i_end_165.max(128).min(n);
        let all_fft_len = seg_take.max(128).next_power_of_two().clamp(128, 8192);
        let all_n_bins = plans.run_hann_fft_pow(&w[..seg_take], all_fft_len);
        let all_tables = plans.get_tables(sr, all_fft_len);
        let all_pow = &plans.spec_pow[..all_n_bins];
        let mut e_lo = 0.0f64;
        let mut e_mid = 0.0f64;
        let mut e_hi = 0.0f64;
        if all_tables.b_lo_1 > all_tables.b_lo_0 {
            for &p in &all_pow[all_tables.b_lo_0..all_tables.b_lo_1] {
                e_lo += p as f64;
            }
        }
        if all_tables.b_mid_1 > all_tables.b_mid_0 {
            for &p in &all_pow[all_tables.b_mid_0..all_tables.b_mid_1] {
                e_mid += p as f64;
            }
        }
        if all_tables.b_hi_1 > all_tables.b_hi_0 {
            for &p in &all_pow[all_tables.b_hi_0..all_tables.b_hi_1] {
                e_hi += p as f64;
            }
        }
        let e_tot = (e_lo + e_mid + e_hi).max(1e-12);
        let band_ratios = [
            (e_lo / e_tot) as f32,
            (e_mid / e_tot) as f32,
            (e_hi / e_tot) as f32,
        ];

        // 20-frame temporal RMS envelope across 0..400 ms (20 ms per frame)
        let hop = ((0.020 * sr as f64).round() as usize).max(1);
        let mut env_curve = [0.0f32; 20];
        let mut env_max = 0.0f32;
        for (fi, dst) in env_curve.iter_mut().enumerate() {
            let s0 = fi * hop;
            let s1 = (s0 + hop).min(n);
            if s1 > s0 {
                let mut sum_sq = 0.0f32;
                for &v in &w[s0..s1] {
                    sum_sq += v * v;
                }
                let r = (sum_sq / ((s1 - s0) as f32) + 1e-10).sqrt();
                *dst = r;
                if r > env_max {
                    env_max = r;
                }
            }
        }
        if env_max > 1e-6 {
            for v in &mut env_curve {
                *v /= env_max;
            }
        }

        let early_rms = (env_curve[0] + env_curve[1] + env_curve[2]) / 3.0;
        let late_rms = env_curve[6..14].iter().sum::<f32>() / 8.0;
        let decay_ratio = late_rms / early_rms.max(1e-6);

        let far_tail_curve = if n >= (0.80 * sr as f64).round() as usize {
            let hop_far = ((0.200 * sr as f64).round() as usize).max(1);
            let start_far = (0.400 * sr as f64).round() as usize;
            let mut ft = [0.0f32; 6];
            for (fi, dst) in ft.iter_mut().enumerate() {
                let s0 = start_far + fi * hop_far;
                let s1 = (s0 + hop_far).min(n);
                if s1 > s0 {
                    let mut sum_sq = 0.0f32;
                    for &v in &w[s0..s1] {
                        sum_sq += v * v;
                    }
                    let r = (sum_sq / ((s1 - s0) as f32) + 1e-10).sqrt();
                    *dst = if env_max > 1e-6 { r / env_max } else { r };
                }
            }
            Some(ft)
        } else {
            None
        };

        let (am_chatter, hf_band_chatter) = compute_chatter_metrics_tls(plans, w, sr);
        let (hf5_chatter, short_flat_p20) = compute_hf5_metrics_tls(plans, w, sr);
        let fine_mod_ring = compute_fine_mod_ring_tls(plans, w, sr);
        let (f0_curve, centroid_curve) = compute_trajectory_curves_tls(plans, w, sr);

        let fine_max_n = ((0.35 * sr as f64).round() as usize).min(n);
        let fine_fft = 4096usize;
        let mut fine_pow_sum = [0.0f32; FINE_SPEC_BINS];
        let fine_step = ((fine_max_n.saturating_sub(fine_fft)) / 3)
            .max(fine_fft / 2)
            .max(1);
        let mut s0_f = 0usize;
        let mut f_cnt = 0usize;
        while s0_f < fine_max_n && f_cnt < 4 {
            let s1_f = (s0_f + fine_fft).min(fine_max_n);
            if s1_f > s0_f + 32 {
                let (p_bins, _) =
                    extract_log48_frame_pow_tls(plans, &w[s0_f..s1_f], sr, fine_fft, false);
                for bi in 0..FINE_SPEC_BINS {
                    fine_pow_sum[bi] += p_bins[bi];
                }
                f_cnt += 1;
            }
            s0_f += fine_step;
        }
        let mut fine_spec_db = [0.0f32; FINE_SPEC_BINS];
        let mut fine_max_db = f32::NEG_INFINITY;
        let inv_fc = 1.0 / (f_cnt.max(1) as f32);
        for bi in 0..FINE_SPEC_BINS {
            let db = 10.0 * (fine_pow_sum[bi] * inv_fc + 1e-10).log10();
            fine_spec_db[bi] = db;
            if db > fine_max_db {
                fine_max_db = db;
            }
        }
        for val in &mut fine_spec_db {
            *val = (*val - fine_max_db).clamp(-48.0, 0.0);
        }

        DrumAudioFeatures {
            peak,
            erb_trans,
            erb_body,
            erb_tail,
            fine_spec_db,
            env_curve,
            far_tail_curve,
            centroid_trans,
            centroid_body,
            flatness_trans,
            flatness_body,
            crest_trans,
            crest_body,
            band_ratios,
            decay_ratio,
            am_chatter,
            hf_band_chatter,
            hf5_chatter,
            short_flat_p20,
            fine_mod_ring,
            f0_curve,
            centroid_curve,
        }
    })
}

fn compute_trajectory_curves_tls(
    plans: &mut DrumFftPlans,
    w_norm: &[f32],
    sr: u32,
) -> ([f32; 8], [f32; 8]) {
    let n = w_norm.len();
    let max_n = ((0.70 * sr as f64).round() as usize).min(n);
    if max_n < 128 {
        return ([0.0; 8], [0.0; 8]);
    }
    let fft_len = (max_n / 5)
        .clamp(512, 2048)
        .next_power_of_two()
        .clamp(512, 2048);
    let half = fft_len / 2;

    let mut frame_rms = [0.0f32; 8];
    let mut frame_bounds = [(0usize, 0usize); 8];
    let mut max_rms = 0.0f32;
    for k in 0..8 {
        let center = (((k as f64) + 0.5) * (max_n as f64) / 8.0).round() as usize;
        let s0 = center.saturating_sub(half).min(max_n.saturating_sub(1));
        let s1 = (s0 + fft_len).min(max_n);
        frame_bounds[k] = (s0, s1);
        if s1 > s0 {
            let mut sum_sq = 0.0f32;
            for &v in &w_norm[s0..s1] {
                sum_sq += v * v;
            }
            let r = (sum_sq / ((s1 - s0) as f32) + 1e-12).sqrt();
            frame_rms[k] = r;
            if r > max_rms {
                max_rms = r;
            }
        }
    }
    if max_rms <= 1e-6 {
        return ([0.0; 8], [0.0; 8]);
    }

    let active_thresh = (0.05 * max_rms).max(0.015);
    let tables = plans.get_tables(sr, fft_len);
    let max_freq = sr as f64 * 0.46;

    let mut f0_curve = [0.0f32; 8];
    let mut centroid_curve = [0.0f32; 8];

    for k in 0..8 {
        if frame_rms[k] <= active_thresh {
            continue;
        }
        let (s0, s1) = frame_bounds[k];
        if s1.saturating_sub(s0) < 16 {
            continue;
        }
        let n_bins = plans.run_hann_fft_pow(&w_norm[s0..s1], fft_len);
        let spec_pow = &plans.spec_pow[..n_bins];

        let mut tot_p = 0.0f64;
        let mut sum_bp = 0.0f64;
        let mut p_max = 0.0f32;
        let mut b_peak = 0usize;
        let valid_bins = tables.b_30_1.saturating_sub(tables.b_30_0);
        if valid_bins > 0 {
            for (off, &p) in spec_pow[tables.b_30_0..tables.b_30_1].iter().enumerate() {
                let pv = p + 1e-12;
                tot_p += pv as f64;
                sum_bp += ((tables.b_30_0 + off) as f64) * (pv as f64);
                if p > p_max {
                    p_max = p;
                    b_peak = tables.b_30_0 + off;
                }
            }
        }
        let cent_hz = ((sum_bp * tables.df) / tot_p.max(1e-12)) as f32;
        centroid_curve[k] = cent_hz.max(30.0).log2();

        let thresh = (p_max * 1e-3).max(1e-12);
        let mut log_sum = 0.0f64;
        let mut lin_sum = 0.0f64;
        let mut act_cnt = 0usize;
        if valid_bins > 0 {
            for &p in &spec_pow[tables.b_30_0..tables.b_30_1] {
                let pv = p + 1e-12;
                if pv >= thresh {
                    log_sum += (pv as f64).ln();
                    lin_sum += pv as f64;
                    act_cnt += 1;
                }
            }
        }
        let flatness = if act_cnt >= 4 {
            let gmean = (log_sum / act_cnt as f64).exp();
            let amean = (lin_sum / act_cnt as f64).max(1e-12);
            (gmean / amean).clamp(0.0, 1.0) as f32
        } else {
            1.0
        };
        let mean_p = (tot_p / (valid_bins.max(1) as f64)) as f32;
        let crest_ratio = p_max / mean_p.max(1e-12);

        if flatness < 0.30 && crest_ratio > 15.0 && b_peak >= 1 && p_max > 1e-9 {
            let b_interp = if b_peak + 1 < n_bins {
                let y0 = (spec_pow[b_peak - 1] + 1e-12).ln() as f64;
                let y1 = (spec_pow[b_peak] + 1e-12).ln() as f64;
                let y2 = (spec_pow[b_peak + 1] + 1e-12).ln() as f64;
                let denom_p = y0 - 2.0 * y1 + y2;
                if denom_p.abs() > 1e-9 {
                    let delta = (0.5 * (y0 - y2) / denom_p).clamp(-0.5, 0.5);
                    (b_peak as f64) + delta
                } else {
                    b_peak as f64
                }
            } else {
                b_peak as f64
            };
            let f_peak = (b_interp * tables.df).clamp(30.0, max_freq) as f32;
            f0_curve[k] = f_peak.log2();
        }
    }

    (f0_curve, centroid_curve)
}

pub(crate) fn compute_drum_tonal_noise_pen(ref_flat_b: f32, g: &SidGenome) -> f32 {
    if ref_flat_b < 0.20 {
        return 0.0;
    }
    let n = (g.wt_len as usize).min(16);
    let mut last_w = None;
    let mut any_noise = false;
    for &wb in &g.wt_wave[..n] {
        if (0x10..0xF0).contains(&wb) {
            let w = wb & 0xF0;
            last_w = Some(w);
            if w == 0x80 {
                any_noise = true;
            }
        }
    }
    let mut pen = 0.0f32;
    if g.wt_loop >= 0 && (g.wt_loop as usize) < n {
        let loop_start = g.wt_loop as usize;
        let mut n_loop = 0usize;
        let mut n_tonal = 0usize;
        for &wb in &g.wt_wave[loop_start..n] {
            if (0x10..0xF0).contains(&wb) {
                n_loop += 1;
                if (wb & 0xF0) != 0x80 {
                    n_tonal += 1;
                }
            }
        }
        if n_loop > 0 {
            if n_tonal > 0 {
                let tonal_frac = n_tonal as f32 / n_loop as f32;
                pen += 1.60 * tonal_frac;
            }
        } else if last_w != Some(0x80) {
            pen += 1.60;
        }
    } else if last_w != Some(0x80) {
        pen += 1.60;
    }
    if !any_noise {
        pen += 1.00;
    }
    pen
}

pub fn compute_drum_patch_loss(
    ref_feat: &DrumAudioFeatures,
    cand_feat: &DrumAudioFeatures,
    cand_genome: Option<&SidGenome>,
) -> f32 {
    if cand_feat.peak < 1e-4 {
        return if ref_feat.peak < 1e-4 { 0.0 } else { 100.0 };
    }

    let d_trans = ref_feat
        .erb_trans
        .iter()
        .zip(cand_feat.erb_trans.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / (24.0 * 16.0);
    let d_body = ref_feat
        .erb_body
        .iter()
        .zip(cand_feat.erb_body.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / (24.0 * 16.0);
    let d_tail = ref_feat
        .erb_tail
        .iter()
        .zip(cand_feat.erb_tail.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / (24.0 * 16.0);
    let d_fine = ref_feat
        .fine_spec_db
        .iter()
        .zip(cand_feat.fine_spec_db.iter())
        .map(|(&a, &b)| (a - b).abs())
        .sum::<f32>()
        / ((FINE_SPEC_BINS as f32) * 16.0);

    let d_env_punch = (0..5)
        .map(|i| (ref_feat.env_curve[i] - cand_feat.env_curve[i]).abs())
        .sum::<f32>()
        / 5.0;
    let d_env_tail = (5..20)
        .map(|i| (ref_feat.env_curve[i] - cand_feat.env_curve[i]).abs())
        .sum::<f32>()
        / 15.0;
    let (d_env_far, far_tail_ex_pen) = match (&ref_feat.far_tail_curve, &cand_feat.far_tail_curve) {
        (Some(rf), Some(cf)) => {
            let mut abs_sum = 0.0f32;
            let mut ex_sum = 0.0f32;
            let mut ex_max = 0.0f32;
            let mut max_rf = 0.0f32;
            for i in 0..6 {
                abs_sum += (rf[i] - cf[i]).abs();
                if rf[i] > max_rf {
                    max_rf = rf[i];
                }
                let ex = (cf[i] - rf[i] - 0.03).max(0.0);
                ex_sum += ex;
                if ex > ex_max {
                    ex_max = ex;
                }
            }
            let ex_mean = ex_sum / 6.0;
            let quiet_w = ((0.08 - max_rf) / 0.06).clamp(0.0, 1.0);
            let ex_pen = (1.50 * ex_mean + 3.00 * ex_max * ex_max)
                + quiet_w * (6.00 * ex_mean + 14.00 * ex_max * ex_max);
            (abs_sum / 6.0, ex_pen)
        }
        _ => {
            let mut ex_sum = 0.0f32;
            let mut ex_max = 0.0f32;
            let mut max_rf = 0.0f32;
            for i in 14..20 {
                let r = ref_feat.env_curve[i];
                let c = cand_feat.env_curve[i];
                if r > max_rf {
                    max_rf = r;
                }
                let ex = (c - r - 0.03).max(0.0);
                ex_sum += ex;
                if ex > ex_max {
                    ex_max = ex;
                }
            }
            let ex_mean = ex_sum / 6.0;
            let quiet_w = ((0.08 - max_rf) / 0.06).clamp(0.0, 1.0);
            let ex_pen = (1.50 * ex_mean + 3.00 * ex_max * ex_max)
                + quiet_w * (6.00 * ex_mean + 14.00 * ex_max * ex_max);
            (0.0, ex_pen)
        }
    };
    let d_dec = (ref_feat.decay_ratio - cand_feat.decay_ratio).abs();

    let c_ref_t = ref_feat.centroid_trans.max(40.0);
    let c_cnd_t = cand_feat.centroid_trans.max(40.0);
    let c_ref_b = ref_feat.centroid_body.max(40.0);
    let c_cnd_b = cand_feat.centroid_body.max(40.0);
    let d_cent_t = (c_cnd_t / c_ref_t).log2().abs() / 2.5;
    let d_cent_b = (c_cnd_b / c_ref_b).log2().abs() / 2.5;

    let ref_flat_b = ref_feat.flatness_body;
    let d_flat_t = (ref_feat.flatness_trans - cand_feat.flatness_trans).abs();
    let d_flat_b = (ref_flat_b - cand_feat.flatness_body).abs();
    let d_crest_t = (ref_feat.crest_trans - cand_feat.crest_trans).abs();
    let d_crest_b = (ref_feat.crest_body - cand_feat.crest_body).abs();

    let d_bands = (0..3)
        .map(|i| (ref_feat.band_ratios[i] - cand_feat.band_ratios[i]).abs())
        .sum::<f32>()
        / 3.0;

    let d_am_chatter = (cand_feat.am_chatter - ref_feat.am_chatter - 0.03).max(0.0);
    let d_am_missing = if ref_feat.am_chatter > 0.12 {
        (ref_feat.am_chatter * 0.70 - cand_feat.am_chatter).max(0.0)
    } else {
        0.0
    };
    let d_hf_chatter = (cand_feat.hf_band_chatter - ref_feat.hf_band_chatter - 0.05).max(0.0);

    // 8-point time-resolved centroid & tonal f0 trajectory + slope/delta matching
    let mut cent_lvl_sum = 0.0f32;
    let mut cent_lvl_cnt = 0usize;
    let mut f0_lvl_sum = 0.0f32;
    let mut f0_lvl_cnt = 0usize;
    for k in 0..8 {
        let rc = ref_feat.centroid_curve[k];
        if rc > 0.0 {
            let cc = cand_feat.centroid_curve[k];
            cent_lvl_sum += if cc > 0.0 {
                (cc - rc).abs() / 2.5
            } else {
                1.0
            };
            cent_lvl_cnt += 1;
        }
        let rf = ref_feat.f0_curve[k];
        if rf > 0.0 {
            let cf = cand_feat.f0_curve[k];
            f0_lvl_sum += if cf > 0.0 {
                (cf - rf).abs() / 2.0
            } else {
                1.0
            };
            f0_lvl_cnt += 1;
        }
    }
    let d_cent_traj = if cent_lvl_cnt > 0 {
        cent_lvl_sum / (cent_lvl_cnt as f32)
    } else {
        0.0
    };
    let d_f0_traj = if f0_lvl_cnt > 0 {
        f0_lvl_sum / (f0_lvl_cnt as f32)
    } else {
        0.0
    };

    let mut cent_slp_sum = 0.0f32;
    let mut cent_slp_cnt = 0usize;
    let mut f0_slp_sum = 0.0f32;
    let mut f0_slp_cnt = 0usize;
    for k in 0..7 {
        let rc0 = ref_feat.centroid_curve[k];
        let rc1 = ref_feat.centroid_curve[k + 1];
        if rc0 > 0.0 && rc1 > 0.0 {
            let ref_d = rc1 - rc0;
            let cc0 = cand_feat.centroid_curve[k];
            let cc1 = cand_feat.centroid_curve[k + 1];
            let cand_d = if cc0 > 0.0 && cc1 > 0.0 {
                cc1 - cc0
            } else {
                0.0
            };
            cent_slp_sum += (cand_d - ref_d).abs() / 1.5;
            cent_slp_cnt += 1;
        }
        let rf0 = ref_feat.f0_curve[k];
        let rf1 = ref_feat.f0_curve[k + 1];
        if rf0 > 0.0 && rf1 > 0.0 {
            let ref_d = rf1 - rf0;
            let cf0 = cand_feat.f0_curve[k];
            let cf1 = cand_feat.f0_curve[k + 1];
            let cand_d = if cf0 > 0.0 && cf1 > 0.0 {
                cf1 - cf0
            } else {
                0.0
            };
            f0_slp_sum += (cand_d - ref_d).abs() / 1.0;
            f0_slp_cnt += 1;
        }
    }
    let d_cent_slope = if cent_slp_cnt > 0 {
        cent_slp_sum / (cent_slp_cnt as f32)
    } else {
        0.0
    };
    let d_f0_slope = if f0_slp_cnt > 0 {
        f0_slp_sum / (f0_slp_cnt as f32)
    } else {
        0.0
    };

    let tonal_noise_pen = cand_genome.map_or(0.0, |g| compute_drum_tonal_noise_pen(ref_flat_b, g));
    let fmr_ex = (cand_feat.fine_mod_ring - ref_feat.fine_mod_ring - 0.04).max(0.0);
    let fmr_pen = 1.40 * fmr_ex * fmr_ex + 0.35 * fmr_ex;
    let d_hf5_chatter = (cand_feat.hf5_chatter - ref_feat.hf5_chatter - 0.06).max(0.0);

    let ref_body_peak = ref_feat
        .erb_body
        .iter()
        .copied()
        .fold(0.0f32, f32::max);
    let ref_trans_peak = ref_feat
        .erb_trans
        .iter()
        .copied()
        .fold(0.0f32, f32::max);
    let mut max_invented_band = 0.0f32;
    let mut max_missing_band = 0.0f32;
    let mut max_band_dev = 0.0f32;
    for b in 0..24 {
        let rl = ref_feat.erb_body[b];
        let cl = cand_feat.erb_body[b];
        if cl > rl {
            let quiet_w = ((ref_body_peak - rl) / 6.0).clamp(0.0, 1.0);
            let ex = ((cl - rl) / 16.0) * quiet_w;
            if ex > max_invented_band {
                max_invented_band = ex;
            }
        } else if rl > cl && ref_body_peak > 1e-3 {
            let prom_w = (1.0 - (ref_body_peak - rl) / 14.0).clamp(0.0, 1.0);
            let miss = ((rl - cl) / 16.0) * prom_w;
            if miss > max_missing_band {
                max_missing_band = miss;
            }
        }
        let body_dev = (rl - cl).abs() / 16.0;
        if body_dev > max_band_dev {
            max_band_dev = body_dev;
        }

        let rlt = ref_feat.erb_trans[b];
        let clt = cand_feat.erb_trans[b];
        if rlt > clt && ref_trans_peak > 1e-3 {
            let prom_wt = (1.0 - (ref_trans_peak - rlt) / 14.0).clamp(0.0, 1.0);
            let miss_t = ((rlt - clt) / 16.0) * prom_wt;
            if miss_t > max_missing_band {
                max_missing_band = miss_t;
            }
        }
        let trans_dev = (rlt - clt).abs() / 16.0;
        if trans_dev > max_band_dev {
            max_band_dev = trans_dev;
        }
    }

    let tonal_f0_w = ((0.22 - ref_flat_b) / 0.07).clamp(0.0, 1.0);
    // Continuous narrowband-tone excess penalty when reference body is broadband noisy (e.g. hi-hats/cymbals)
    // and candidate injects a narrow tonal beep (lower flatness / higher spectral crest than reference).
    let broadband_w = ((ref_flat_b - 0.10) / 0.15).clamp(0.0, 1.0);
    let flat_def = (ref_flat_b - cand_feat.flatness_body - 0.04).max(0.0);
    let crest_ex = (cand_feat.crest_body - ref_feat.crest_body - 0.08).max(0.0);
    let sf_w = ((ref_feat.short_flat_p20 - 0.10) / 0.10).clamp(0.0, 1.0);
    let short_flat_def = (ref_feat.short_flat_p20 - cand_feat.short_flat_p20 - 0.04).max(0.0);
    let narrowband_tone_pen = broadband_w
        * (2.20 * flat_def * flat_def
            + 2.50 * crest_ex * crest_ex
            + sf_w * (18.0 * short_flat_def * short_flat_def + 4.0 * short_flat_def));

    #[inline]
    fn pearson_corr_slices(a_slices: &[&[f32]], b_slices: &[&[f32]]) -> f32 {
        let mut sum_a = 0.0f32;
        let mut sum_b = 0.0f32;
        let mut n = 0usize;
        for (sa, sb) in a_slices.iter().zip(b_slices.iter()) {
            for (&va, &vb) in sa.iter().zip(sb.iter()) {
                sum_a += va;
                sum_b += vb;
                n += 1;
            }
        }
        if n == 0 {
            return 1.0;
        }
        let inv_n = 1.0 / (n as f32);
        let mean_a = sum_a * inv_n;
        let mean_b = sum_b * inv_n;
        let mut cov = 0.0f32;
        let mut var_a = 0.0f32;
        let mut var_b = 0.0f32;
        for (sa, sb) in a_slices.iter().zip(b_slices.iter()) {
            for (&va, &vb) in sa.iter().zip(sb.iter()) {
                let da = va - mean_a;
                let db = vb - mean_b;
                cov += da * db;
                var_a += da * da;
                var_b += db * db;
            }
        }
        let denom = (var_a * var_b).sqrt();
        if denom > 1e-6 {
            (cov / denom).clamp(-1.0, 1.0)
        } else {
            0.0
        }
    }

    let r_erb = pearson_corr_slices(
        &[&ref_feat.erb_trans, &ref_feat.erb_body, &ref_feat.erb_tail],
        &[&cand_feat.erb_trans, &cand_feat.erb_body, &cand_feat.erb_tail],
    );
    let r_fine = pearson_corr_slices(&[&ref_feat.fine_spec_db], &[&cand_feat.fine_spec_db]);
    let d_corr_erb = 1.0 - r_erb.max(0.0);
    let d_corr_fine = 1.0 - r_fine.max(0.0);

    // Peak deficit capped at 0.25 (mirrors patch_loss.rs:257 so clean SID drums at 0.25..0.5
    // are not penalized against normalized 0.8..1.0 references, while clamping to ref_feat.peak
    // preserves self_loss(x, x) == 0 for quiet references).
    let peak_floor = ref_feat.peak.min(0.25);
    let peak_deficit = (peak_floor / cand_feat.peak.max(1e-4)).ln().max(0.0);
    let peak_def_pen = 0.5 * peak_deficit * peak_deficit;

    1.25 * d_trans
        + 1.35 * d_body
        + 0.55 * d_tail
        + 0.55 * d_fine
        + 2.60 * d_env_punch
        + 1.00 * d_env_tail
        + 2.20 * d_env_far
        + far_tail_ex_pen
        + 0.45 * d_dec
        + 0.70 * d_cent_t
        + 1.40 * d_cent_b
        + 1.60 * d_flat_t
        + 1.40 * d_flat_b
        + 1.10 * d_crest_t
        + 1.00 * d_crest_b
        + 1.80 * d_bands
        + 2.50 * d_am_chatter
        + 1.80 * d_am_missing
        + 2.50 * d_hf_chatter
        + 2.50 * d_hf5_chatter
        + 0.65 * d_cent_traj
        + 0.85 * d_cent_slope
        + tonal_f0_w * (0.90 * d_f0_traj + 1.25 * d_f0_slope)
        + 1.80 * max_invented_band
        + 1.40 * max_missing_band
        + 0.45 * max_band_dev * max_band_dev
        + 1.35 * d_corr_erb
        + 0.75 * d_corr_fine
        + narrowband_tone_pen
        + tonal_noise_pen
        + fmr_pen
        + peak_def_pen
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_drum_at_gate(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_sec: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    let target_sec = n_target as f64 / (renderer.sr as f64);
    let aa_decim = renderer.sr >= 44100;
    let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry_with_len_ex(
        g,
        crate::sid_model::SynthNoteParams::new(eff_pitch, gate_sec, 1.0, 1),
        true,
        aa_decim,
        Some(target_sec + 0.025),
    );
    let mut wav = renderer.apply_filter_to_dry_ex(
        &dry,
        n_frames,
        has_t0,
        filter,
        g.role_ch,
        true,
        aa_decim,
        eff_pitch,
    );
    if wav.len() > n_target {
        wav.truncate(n_target);
    } else if wav.len() < n_target {
        wav.resize(n_target, 0.0);
    }
    let cand_feat = compute_drum_audio_features(&wav, renderer.sr);
    compute_drum_patch_loss(ref_feat, &cand_feat, Some(g))
}

#[inline]
pub(super) fn drum_dual_gate_identical(g: &SidGenome, gate_long: f64, gate_short: f64) -> bool {
    if (gate_long - gate_short).abs() < 1e-4 {
        return true;
    }
    // When S == 0, D == R, fast attack (A <= 2 -> <= 16 ms < 80 ms), and no mid-WT 0xF5/0xF6 or Gate=0
    // transitions, releasing the gate at 80 ms vs 140 ms clocks the exact same decay/release rate!
    let a = (g.ad >> 4) & 0x0F;
    let d = g.ad & 0x0F;
    let s = (g.sr >> 4) & 0x0F;
    let r = g.sr & 0x0F;
    if s != 0 || d != r || a > 2 {
        return false;
    }
    let n = (g.wt_len as usize).min(16);
    for &w in &g.wt_wave[..n] {
        if w == 0xF5 || w == 0xF6 {
            return false;
        }
        if (0x10..0xF0).contains(&w) && (w & 0x01) == 0 {
            return false;
        }
    }
    true
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_drum_dual_gate(
    g: &SidGenome,
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
) -> f32 {
    if drum_dual_gate_identical(g, gate_long, gate_short) {
        return eval_drum_at_gate(g, filter, eff_pitch, gate_long, n_target, ref_feat, renderer);
    }
    DRUM_GATE_LONG_W * eval_drum_at_gate(g, filter, eff_pitch, gate_long, n_target, ref_feat, renderer)
        + DRUM_GATE_SHORT_W * eval_drum_at_gate(g, filter, eff_pitch, gate_short, n_target, ref_feat, renderer)
}

#[allow(clippy::too_many_arguments)]
pub(super) fn eval_drum_cands(
    cands: &[SidGenome],
    filter: Option<&FilterSpec>,
    eff_pitch: i32,
    gate_long: f64,
    gate_short: f64,
    n_target: usize,
    ref_feat: &DrumAudioFeatures,
    renderer: &FastGt2SidRenderer,
    use_par: bool,
) -> Vec<f32> {
    if cands.len() >= 16 {
        if let Some(cuda) = crate::cuda_backend::global_cuda_engine() {
            let use_gpu_loss = cuda.has_drum_loss_gpu();
            if use_gpu_loss || cands.len() >= 64 {
                let target_sec = n_target as f64 / (renderer.sr as f64);
                let aa_decim = renderer.sr >= 44100;
                let build_job =
                    |g: &SidGenome, gate_sec: f64| -> (crate::cuda_backend::GpuNoteJob, usize) {
                        let vf = renderer.build_voice_frames_ex(
                            g,
                            eff_pitch,
                            gate_sec,
                            1.0,
                            1,
                            true,
                            Some(target_sec + 0.025),
                            None,
                            0.0,
                        );
                        let nf = vf.n_frames;
                        let voice_bit = 1u8 << (g.role_ch & 0x07);
                        let voice_is_filtered = filter.is_some_and(|sf| {
                            crate::sid_model::filter_is_active_for_voice_bit(sf, voice_bit)
                        });
                        let (frame_cut, frame_res, mut frame_fmode) = if voice_is_filtered {
                            renderer.compute_filter_frames_raw(filter, nf, eff_pitch)
                        } else {
                            (vec![0xFF; nf], vec![0; nf], vec![0x90; nf])
                        };
                        if voice_is_filtered {
                            crate::sid_model::normalize_fmode_for_single_voice(&mut frame_fmode, voice_bit);
                        }
                        let job = crate::cuda_backend::GpuNoteJob {
                            frame_ctrl: vf.frame_ctrl,
                            frame_freq: vf.frame_freq,
                            frame_pw: vf.frame_pw,
                            frame_ad: vf.frame_ad,
                            frame_sr: vf.frame_sr,
                            frame_cut,
                            frame_res,
                            frame_fmode,
                            voice_is_filtered,
                            trim_test_f0: vf.has_test_f0,
                            ring_mod_ratio: g.ring_mod_ratio,
                            mod_ratio_end: g.mod_ratio_end,
                            mod_sweep_ticks: g.mod_sweep_ticks,
                        };
                        (job, nf)
                    };

                let long_built: Vec<(crate::cuda_backend::GpuNoteJob, usize)> = if use_par {
                    cands.par_iter().map(|g| build_job(g, gate_long)).collect()
                } else {
                    cands.iter().map(|g| build_job(g, gate_long)).collect()
                };
                let nf_long = long_built.iter().map(|(_, nf)| *nf).max().unwrap_or(1);
                let jobs_long: Vec<crate::cuda_backend::GpuNoteJob> =
                    long_built.into_iter().map(|(j, _)| j).collect();
                let n_out_l = nf_long * renderer.samples_per_frame;

                let need_short_idx: Vec<usize> = cands
                    .iter()
                    .enumerate()
                    .filter_map(|(i, g)| {
                        (!drum_dual_gate_identical(g, gate_long, gate_short)).then_some(i)
                    })
                    .collect();

                if use_gpu_loss && n_out_l >= n_target {
                    let n_eval_l = (n_target + renderer.samples_per_frame).min(n_out_l);
                    if let Ok(ref_h) = cuda.upload_drum_ref_features(
                        std::slice::from_ref(ref_feat),
                        renderer.sr,
                        n_target,
                    ) {
                        let cfg_l = crate::cuda_backend::FusedBatchConfig {
                            sample_rate: renderer.sr,
                            is_6581: renderer.is_6581,
                            aa_decimation: aa_decim,
                            n_frames: nf_long,
                            samples_per_frame: renderer.samples_per_frame,
                            n_out_samples: n_eval_l,
                            peak_norm: true,
                        };
                        if let Ok(mut losses_l) = cuda.render_fused_drum_losses_batch(
                            &jobs_long,
                            &ref_h,
                            cands,
                            cfg_l,
                        ) {
                            if need_short_idx.is_empty() {
                                return losses_l;
                            }
                            let short_built: Vec<(crate::cuda_backend::GpuNoteJob, usize)> =
                                if use_par {
                                    need_short_idx
                                        .par_iter()
                                        .map(|&idx| build_job(&cands[idx], gate_short))
                                        .collect()
                                } else {
                                    need_short_idx
                                        .iter()
                                        .map(|&idx| build_job(&cands[idx], gate_short))
                                        .collect()
                                };
                            let nf_short =
                                short_built.iter().map(|(_, nf)| *nf).max().unwrap_or(1);
                            let jobs_short: Vec<crate::cuda_backend::GpuNoteJob> =
                                short_built.into_iter().map(|(j, _)| j).collect();
                            let short_genomes: Vec<SidGenome> =
                                need_short_idx.iter().map(|&idx| cands[idx]).collect();
                            let n_out_s = nf_short * renderer.samples_per_frame;
                            if n_out_s >= n_target {
                                let n_eval_s = (n_target + renderer.samples_per_frame).min(n_out_s);
                                let cfg_s = crate::cuda_backend::FusedBatchConfig {
                                    n_frames: nf_short,
                                    n_out_samples: n_eval_s,
                                    ..cfg_l
                                };
                                if let Ok(losses_s) = cuda.render_fused_drum_losses_batch(
                                    &jobs_short,
                                    &ref_h,
                                    &short_genomes,
                                    cfg_s,
                                ) {
                                    for (idx, ls) in
                                        need_short_idx.into_iter().zip(losses_s)
                                    {
                                        losses_l[idx] = DRUM_GATE_LONG_W * losses_l[idx]
                                            + DRUM_GATE_SHORT_W * ls;
                                    }
                                    return losses_l;
                                }
                            }
                        }
                    }
                }

                if cands.len() >= 64 {
                    let cfg_l = crate::cuda_backend::FusedBatchConfig {
                        sample_rate: renderer.sr,
                        is_6581: renderer.is_6581,
                        aa_decimation: aa_decim,
                        n_frames: nf_long,
                        samples_per_frame: renderer.samples_per_frame,
                        n_out_samples: n_out_l,
                        peak_norm: true,
                    };
                    if let Ok((wavs_l, _, _)) = cuda.render_fused_batch(&jobs_long, cfg_l) {
                        let mut short_wavs_opt: Option<Vec<Option<Vec<f32>>>> = None;
                        if need_short_idx.is_empty() {
                            short_wavs_opt = Some(vec![None; cands.len()]);
                        } else {
                            let short_built: Vec<(crate::cuda_backend::GpuNoteJob, usize)> =
                                if use_par {
                                    need_short_idx
                                        .par_iter()
                                        .map(|&idx| build_job(&cands[idx], gate_short))
                                        .collect()
                                } else {
                                    need_short_idx
                                        .iter()
                                        .map(|&idx| build_job(&cands[idx], gate_short))
                                        .collect()
                                };
                            let nf_short =
                                short_built.iter().map(|(_, nf)| *nf).max().unwrap_or(1);
                            let jobs_short: Vec<crate::cuda_backend::GpuNoteJob> =
                                short_built.into_iter().map(|(j, _)| j).collect();
                            let n_out_s = nf_short * renderer.samples_per_frame;
                            let cfg_s = crate::cuda_backend::FusedBatchConfig {
                                n_frames: nf_short,
                                n_out_samples: n_out_s,
                                ..cfg_l
                            };
                            if let Ok((wavs_s, _, _)) = cuda.render_fused_batch(&jobs_short, cfg_s) {
                                let mut mapped = vec![None; cands.len()];
                                for (idx, w) in need_short_idx.into_iter().zip(wavs_s) {
                                    mapped[idx] = Some(w);
                                }
                                short_wavs_opt = Some(mapped);
                            }
                        }

                        if let Some(short_wavs) = short_wavs_opt {
                            let score_pair = |(i, (mut wl, ws_opt)): (
                                usize,
                                (Vec<f32>, Option<Vec<f32>>),
                            )|
                             -> f32 {
                                let g = &cands[i];
                                if wl.len() > n_target {
                                    wl.truncate(n_target);
                                } else if wl.len() < n_target {
                                    wl.resize(n_target, 0.0);
                                }
                                let fl_long = compute_drum_patch_loss(
                                    ref_feat,
                                    &compute_drum_audio_features(&wl, renderer.sr),
                                    Some(g),
                                );
                                if let Some(mut ws) = ws_opt {
                                    if ws.len() > n_target {
                                        ws.truncate(n_target);
                                    } else if ws.len() < n_target {
                                        ws.resize(n_target, 0.0);
                                    }
                                    let fl_short = compute_drum_patch_loss(
                                        ref_feat,
                                        &compute_drum_audio_features(&ws, renderer.sr),
                                        Some(g),
                                    );
                                    DRUM_GATE_LONG_W * fl_long + DRUM_GATE_SHORT_W * fl_short
                                } else {
                                    fl_long
                                }
                            };
                            return if use_par {
                                wavs_l
                                    .into_par_iter()
                                    .zip(short_wavs.into_par_iter())
                                    .enumerate()
                                    .map(score_pair)
                                    .collect()
                            } else {
                                wavs_l
                                    .into_iter()
                                    .zip(short_wavs)
                                    .enumerate()
                                    .map(score_pair)
                                    .collect()
                            };
                        }
                    }
                }
            }
        }
    }

    let eval_one = |g: &SidGenome| {
        eval_drum_dual_gate(
            g,
            filter,
            eff_pitch,
            gate_long,
            gate_short,
            n_target,
            ref_feat,
            renderer,
        )
    };
    if use_par {
        cands.par_iter().map(eval_one).collect()
    } else {
        cands.iter().map(eval_one).collect()
    }
}
