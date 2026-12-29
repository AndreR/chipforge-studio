use super::*;

type TlsFftCache = (
    RealFftPlanner<f32>,
    HashMap<usize, Arc<dyn RealToComplex<f32>>>,
    HashMap<usize, Vec<f32>>,
);

thread_local! {
    static TLS_REAL_FFT_CACHE: RefCell<TlsFftCache> =
        RefCell::new((RealFftPlanner::<f32>::new(), HashMap::new(), HashMap::new()));
}

#[inline]
pub(super) fn get_tls_real_fft(len: usize) -> Arc<dyn RealToComplex<f32>> {
    TLS_REAL_FFT_CACHE.with(|cell| {
        let mut guard = cell.borrow_mut();
        let (ref mut planner, ref mut plans, _) = *guard;
        Arc::clone(plans.entry(len).or_insert_with(|| planner.plan_fft_forward(len)))
    })
}

#[inline]
pub(super) fn get_tls_hanning(len: usize) -> Vec<f32> {
    TLS_REAL_FFT_CACHE.with(|cell| {
        let mut guard = cell.borrow_mut();
        let (_, _, ref mut wins) = *guard;
        wins.entry(len).or_insert_with(|| hanning_window(len)).clone()
    })
}

pub static ERB_CONSTS: LazyLock<ErbConsts> = LazyLock::new(ErbConsts::new);

pub struct ErbConsts {
    pub error_weights: [f32; 24],
    pub peak_weights: [f32; 24],
    pub hf_mask: [bool; 24],
    pub presence_mask: [bool; 24],
    pub tilt_vec: [f32; 24],
    pub short_weights: [f32; 9],
}

impl ErbConsts {
    fn new() -> Self {
        let sum_e: f32 = RAW_ERB_EAR_WEIGHTS.iter().sum();
        let mean_e: f32 = sum_e / 24.0;
        let mut error_weights = [0.0f32; 24];
        let mut peak_weights = [0.0f32; 24];
        let mut hf_mask = [false; 24];
        let mut presence_mask = [false; 24];
        let mut tilt_vec = [0.0f32; 24];

        for i in 0..24 {
            error_weights[i] = RAW_ERB_EAR_WEIGHTS[i] / sum_e;
            peak_weights[i] = RAW_ERB_EAR_WEIGHTS[i] / mean_e;
            let center = 0.5 * (ERB_BAND_EDGES[i] + ERB_BAND_EDGES[i + 1]);
            hf_mask[i] = center >= 4800.0;
            presence_mask[i] = (1500.0..=4500.0).contains(&center);
            let t = ((center.max(30.0) / 700.0).log2() / 3.5).clamp(-1.0, 1.0);
            tilt_vec[i] = t as f32;
        }

        let sum_s: f32 = RAW_SHORT_BAND_WEIGHTS.iter().sum();
        let mut short_weights = [0.0f32; 9];
        for i in 0..9 {
            short_weights[i] = RAW_SHORT_BAND_WEIGHTS[i] / sum_s;
        }

        Self {
            error_weights,
            peak_weights,
            hf_mask,
            presence_mask,
            tilt_vec,
            short_weights,
        }
    }
}

pub(super) fn next_5_smooth_even(n: usize) -> usize {
    let mut val = n.max(2);
    if val % 2 == 1 {
        val += 1;
    }
    loop {
        let mut x = val;
        for &p in &[2usize, 3, 5] {
            while x.is_multiple_of(p) {
                x /= p;
            }
        }
        if x == 1 {
            return val;
        }
        val += 2;
    }
}

pub(super) fn hanning_window(n: usize) -> Vec<f32> {
    if n <= 1 {
        return vec![1.0; n];
    }
    let denom = (n - 1) as f32;
    (0..n)
        .map(|i| 0.5 - 0.5 * (2.0 * PI * (i as f32) / denom).cos())
        .collect()
}

pub struct FeatureMasks {
    pub sr: u32,
    pub hop: usize,
    pub win_len: usize,
    pub fft_len: usize,
    pub n_bins: usize,
    pub window: Vec<f32>,
    pub freqs: Vec<f32>,
    pub f0: f64,
    pub dc_max_hz: f32,
    pub harm_bin_ranges: [Option<(usize, usize)>; 16],
    pub harm_weights: [f32; 16],
    pub erb_bin_ranges: [(usize, usize); 24],
    pub sub_mask: Vec<bool>,
    pub interharm_mask: Vec<bool>,
    pub has_sub: bool,
    pub has_inter: bool,
    pub valid_f_mask: Vec<bool>,
    pub bin_to_chroma: Vec<(u8, f32)>,
    pub bin_to_fine48: Vec<i8>,
    pub flat_b0: usize,
    pub flat_b1: usize,
    pub s_win: usize,
    pub s_hop: usize,
    pub s_fft_len: usize,
    pub s_nbins: usize,
    pub s_window: Vec<f32>,
    pub s_band_ranges: [(usize, usize); 9],
    pub e_win: usize,
    pub e_hop: usize,
    pub v_win: usize,
    pub v_fft_len: usize,
    pub v_lo_b: [usize; 5],
    pub v_hi_b: [usize; 5],
    pub v_hann: Vec<f32>,
    pub vib_lo_bin: usize,
    pub vib_hi_bin: usize,
    pub vib_valid: bool,
    pub fft_main: Arc<dyn RealToComplex<f32>>,
    pub fft_short: Arc<dyn RealToComplex<f32>>,
    pub t_win: Vec<f32>,
    pub t_k0: usize,
    pub t_k1: usize,
    pub fft_tick_flux: Arc<dyn RealToComplex<f32>>,
}

type FeatureMaskKey = (u32, usize, i32);

static FEAT_MASK_CACHE: LazyLock<Mutex<HashMap<FeatureMaskKey, Arc<FeatureMasks>>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));

pub(crate) fn get_feature_masks(sr: u32, win_len: usize, midi_pitch: i32) -> Arc<FeatureMasks> {
    let key = (sr, win_len, midi_pitch);
    {
        let cache = FEAT_MASK_CACHE.lock().unwrap();
        if let Some(m) = cache.get(&key) {
            return Arc::clone(m);
        }
    }

    let window = hanning_window(win_len);
    let fft_len = win_len.next_power_of_two();
    let n_bins = fft_len / 2 + 1;
    let df = sr as f64 / fft_len as f64;
    let freqs: Vec<f32> = (0..n_bins).map(|i| (i as f64 * df) as f32).collect();
    let f0 = midi_pitch_to_hz(midi_pitch);

    let mut harm_bin_ranges = [None; 16];
    let mut in_harmonic_bins = vec![false; n_bins];
    let max_h_nyq = ((sr as f64 * 0.46) / f0.max(20.0)).floor() as usize;
    let max_h = max_h_nyq.min(64);
    let bw_floor = (f0 * 0.42).min((1.5 * df).max(38.0));

    for h in 1..=max_h {
        let fh = (h as f64) * f0;
        let bw = bw_floor.max(fh * 0.045);
        let lo = fh - bw;
        let hi = fh + bw;
        let mut first = None;
        let mut last = 0usize;
        for (b, &fr) in freqs.iter().enumerate() {
            let f64_fr = fr as f64;
            if f64_fr >= lo && f64_fr <= hi {
                in_harmonic_bins[b] = true;
                if first.is_none() {
                    first = Some(b);
                }
                last = b;
            }
        }
        if h <= 16 {
            if let Some(f_b) = first {
                harm_bin_ranges[h - 1] = Some((f_b, last));
            }
        }
    }

    let mut harm_weights = [0.0f32; 16];
    let mut sum_hw = 0.0f32;
    for (i, slot) in harm_weights.iter_mut().enumerate() {
        let w = 1.0 / ((i + 1) as f32).sqrt();
        *slot = w;
        sum_hw += w;
    }
    let mean_hw = sum_hw / 16.0;
    for w in &mut harm_weights {
        *w /= mean_hw;
    }

    let mut erb_bin_ranges = [(0usize, 0usize); 24];
    for b_i in 0..24 {
        let f_lo = ERB_BAND_EDGES[b_i];
        let f_hi = ERB_BAND_EDGES[b_i + 1];
        let mut start = n_bins;
        let mut end = 0usize;
        for (b, &fr) in freqs.iter().enumerate() {
            let f64_fr = fr as f64;
            if f64_fr >= f_lo && f64_fr < f_hi {
                if b < start {
                    start = b;
                }
                end = b + 1;
            }
        }
        erb_bin_ranges[b_i] = if start < end { (start, end) } else { (0, 0) };
    }

    let sr_scale = (sr as f64 / 22050.0).max(0.25);
    let s_min = (128.0 * sr_scale).round() as usize;
    let s_max = next_5_smooth_even((640.0 * sr_scale).round() as usize);
    let s_win_raw = ((2.5 * sr as f64 / f0.max(65.0)).round() as usize).max(s_min);
    let s_win = next_5_smooth_even(s_win_raw).min(s_max);
    let s_window = hanning_window(s_win);
    let s_fft_len = s_win.next_power_of_two();
    let s_nbins = s_fft_len / 2 + 1;
    let s_df = sr as f64 / s_fft_len as f64;
    let mut s_band_ranges = [(0usize, 0usize); 9];
    for b_i in 0..9 {
        let f_lo = SHORT_BAND_EDGES[b_i];
        let f_hi = SHORT_BAND_EDGES[b_i + 1];
        let mut start = s_nbins;
        let mut end = 0usize;
        for b in 0..s_nbins {
            let fr = b as f64 * s_df;
            if fr >= f_lo && fr < f_hi {
                if b < start {
                    start = b;
                }
                end = b + 1;
            }
        }
        s_band_ranges[b_i] = if start < end { (start, end) } else { (0, 0) };
    }

    let e_min = (64.0 * sr_scale).round() as usize;
    let e_max = (320.0 * sr_scale).round() as usize;
    let e_win = ((1.2 * sr as f64 / f0.max(65.0)).round() as usize).clamp(e_min, e_max);
    let s_hop = ((64.0 * sr_scale).round() as usize).max(16);
    let e_hop = ((32.0 * sr_scale).round() as usize).max(8);
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let v_win = ((3.2 * sr as f64 / f0.max(40.0)).round() as usize).clamp(hop * 2, hop * 3);
    let v_fft_len = next_5_smooth_even((v_win * 2).max(2048));
    let df_v = sr as f64 / v_fft_len as f64;
    let n_vbins = v_fft_len / 2 + 1;
    let mut v_lo_b = [0usize; 5];
    let mut v_hi_b = [0usize; 5];
    for h_i in 0..5usize {
        let h_f = (h_i + 1) as f64;
        let lo_mul = 0.80f64.max((h_f - 0.45) / h_f);
        let hi_mul = 1.25f64.min((h_f + 0.45) / h_f);
        let v_center_hz = h_f * f0;
        v_lo_b[h_i] = (((v_center_hz * lo_mul) / df_v).floor() as usize).max(1);
        v_hi_b[h_i] = (((v_center_hz * hi_mul) / df_v).ceil() as usize).min(n_vbins.saturating_sub(2));
    }
    let v_hann = hanning_window(v_win);
    let df_hz_sp = sr as f32 / fft_len as f32;
    let dc_max_hz = (0.65 * (f0 as f32)).min(160.0).max(df_hz_sp * 1.5);

    let (vib_lo_bin, vib_hi_bin) = if f0 >= 55.0 {
        let mut vib_h = 1usize;
        for &h_cand in &[3usize, 2, 4, 5, 6, 7, 8, 1] {
            let fh = (h_cand as f64) * f0;
            if (350.0..=4500.0).contains(&fh) {
                vib_h = h_cand;
                break;
            }
        }
        let vib_f_target = (vib_h as f64) * f0;
        let half_bw = (vib_f_target * 0.055).min(f0 * 0.42);
        let lo = (((vib_f_target - half_bw) * (fft_len as f64) / (sr as f64)).floor() as usize).max(1);
        let hi = (((vib_f_target + half_bw) * (fft_len as f64) / (sr as f64)).ceil() as usize)
            .min(n_bins.saturating_sub(2));
        (lo, hi)
    } else {
        (0, 0)
    };

    let sub_mask: Vec<bool> = if f0 >= 140.0 {
        freqs
            .iter()
            .map(|&fr| (fr as f64) >= 25.0 && (fr as f64) < f0 * 0.65)
            .collect()
    } else {
        vec![false; n_bins]
    };

    let hi_f_cap = ((sr as f64) * 0.45).min(22050.0 * 0.45);
    let interharm_mask: Vec<bool> = if f0 >= 3.5 * df {
        let lo_f = (f0 * 0.72).max(220.0);
        freqs
            .iter()
            .enumerate()
            .map(|(b, &fr)| (fr as f64) >= lo_f && (fr as f64) <= hi_f_cap && !in_harmonic_bins[b])
            .collect()
    } else {
        vec![false; n_bins]
    };

    let valid_f_mask: Vec<bool> = freqs
        .iter()
        .map(|&fr| (fr as f64) >= f0 * 0.75 && (fr as f64) <= hi_f_cap)
        .collect();

    let flat_hi_hz = 10500.0f64.min((sr as f64) * 0.48);
    let mut flat_b0 = n_bins;
    let mut flat_b1 = 0usize;
    for (b, &fr) in freqs.iter().enumerate() {
        let f64_fr = fr as f64;
        if f64_fr >= 50.0 && f64_fr <= flat_hi_hz {
            if b < flat_b0 {
                flat_b0 = b;
            }
            flat_b1 = b + 1;
        }
    }
    if flat_b0 >= flat_b1 {
        flat_b0 = 0;
        flat_b1 = 0;
    }

    let mut planner = RealFftPlanner::<f32>::new();
    let fft_main = planner.plan_fft_forward(fft_len);
    let fft_short = planner.plan_fft_forward(s_fft_len);

    let nyq_hz = sr as f64 * 0.45;
    let mut bin_to_chroma = vec![(255u8, 0.0f32); n_bins];
    if f0 >= 40.0 {
        let f_lo_c = (f0 * 0.75).max(40.0);
        let f_hi_c = nyq_hz.min(f0 * 8.5).min(3600.0);
        for b in 1..n_bins {
            let fr = freqs[b] as f64;
            if fr >= f_lo_c && fr <= f_hi_c {
                let st = 12.0 * (fr / f0).log2();
                let nearest = st.round();
                if (st - nearest).abs() <= 0.45 {
                    let cls = (nearest as i32).rem_euclid(12) as u8;
                    let w_sal = (1.0 / (1.0 + 0.35 * (st / 12.0).max(0.0))) as f32;
                    bin_to_chroma[b] = (cls, w_sal);
                }
            }
        }
    }

    let mut bin_to_fine48 = vec![-1i8; n_bins];
    let fine_lo = 60.0f64;
    let fine_hi = nyq_hz.max(fine_lo * 2.0);
    let fine_log_span = (fine_hi / fine_lo).ln().max(1e-6);
    for b in 1..n_bins {
        let fr = freqs[b] as f64;
        if fr >= fine_lo && fr <= fine_hi {
            let bi = (((fr / fine_lo).ln() / fine_log_span) * 48.0).floor() as isize;
            bin_to_fine48[b] = bi.clamp(0, 47) as i8;
        }
    }

    let t_hop = (win_len / 2).max(1);
    let t_fft = if t_hop <= 2048 {
        (t_hop * 2).max(1024).next_power_of_two().min(2048)
    } else {
        t_hop.next_power_of_two()
    };
    let t_win = hanning_window(t_hop);
    let df_t = sr as f64 / t_fft as f64;
    let max_half = (t_fft / 2).saturating_sub(1);
    let t_k0 = ((50.0 / df_t).ceil() as usize).clamp(1, max_half);
    let t_k1 = ((6000.0 / df_t).floor() as usize).clamp(t_k0, max_half);
    let fft_tick_flux = planner.plan_fft_forward(t_fft);

    let has_sub = sub_mask.iter().any(|&v| v);
    let has_inter = interharm_mask.iter().any(|&v| v);
    let vib_valid = vib_hi_bin > vib_lo_bin + 1;

    let val = Arc::new(FeatureMasks {
        sr,
        hop,
        win_len,
        fft_len,
        n_bins,
        window,
        freqs,
        f0,
        dc_max_hz,
        harm_bin_ranges,
        harm_weights,
        erb_bin_ranges,
        sub_mask,
        interharm_mask,
        has_sub,
        has_inter,
        valid_f_mask,
        bin_to_chroma,
        bin_to_fine48,
        flat_b0,
        flat_b1,
        s_win,
        s_hop,
        s_fft_len,
        s_nbins,
        s_window,
        s_band_ranges,
        e_win,
        e_hop,
        v_win,
        v_fft_len,
        v_lo_b,
        v_hi_b,
        v_hann,
        vib_lo_bin,
        vib_hi_bin,
        vib_valid,
        fft_main,
        fft_short,
        t_win,
        t_k0,
        t_k1,
        fft_tick_flux,
    });

    let mut cache = FEAT_MASK_CACHE.lock().unwrap();
    if cache.len() > 2048 {
        cache.clear();
    }
    cache.insert(key, Arc::clone(&val));
    val
}

pub(super) fn percentile_active(vals: &[f32], pct_num: usize, pct_den: usize, min_frac_of_max: f32) -> f32 {
    let max_v = vals.iter().copied().fold(0.0f32, f32::max);
    if max_v <= 0.0 {
        return 0.0;
    }
    let thresh = max_v * min_frac_of_max;
    let mut active: Vec<f32> = vals.iter().copied().filter(|&v| v >= thresh).collect();
    if active.len() < 2 {
        return max_v;
    }
    active.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let idx = ((active.len() - 1) * pct_num) / pct_den;
    active[idx]
}

