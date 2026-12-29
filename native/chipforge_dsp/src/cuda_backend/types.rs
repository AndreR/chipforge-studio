use super::*;

#[repr(C)]
#[derive(Clone)]
pub struct FeatureMasksGpu {
    pub sr: u32,
    pub hop: i32,
    pub win_len: i32,
    pub n_bins: i32,
    pub m_main: i32,
    pub s_win: i32,
    pub s_hop: i32,
    pub s_nbins: i32,
    pub m_short: i32,
    pub e_win: i32,
    pub e_hop: i32,
    pub v_win: i32,
    pub v_fft_len: i32,
    pub v_lo_b: [i32; 5],
    pub v_hi_b: [i32; 5],
    pub vib_valid: i32,
    pub has_sub: i32,
    pub has_inter: i32,
    pub flat_b0: i32,
    pub flat_b1: i32,
    pub f0: f32,
    pub dc_max_hz: f32,
    pub harm_b0: [i32; 16],
    pub harm_b1: [i32; 16],
    pub harm_weights: [f32; 16],
    pub erb_b0: [i32; 24],
    pub erb_b1: [i32; 24],
    pub s_band_b0: [i32; 9],
    pub s_band_b1: [i32; 9],
    pub erb_error_weights: [f32; 24],
    pub short_weights: [f32; 9],
    pub window: [f32; RESID_FEAT_MAX_WIN_LEN],
    pub s_window: [f32; RESID_FEAT_MAX_S_WIN],
    pub v_hann: [f32; RESID_FEAT_MAX_V_WIN],
    pub freqs: [f32; RESID_FEAT_MAX_BINS],
    pub chroma_w: [f32; RESID_FEAT_MAX_BINS],
    pub sub_mask: [u8; RESID_FEAT_MAX_BINS],
    pub interharm_mask: [u8; RESID_FEAT_MAX_BINS],
    pub valid_f_mask: [u8; RESID_FEAT_MAX_BINS],
    pub chroma_cls: [u8; RESID_FEAT_MAX_BINS],
    pub fine48_bin: [i8; RESID_FEAT_MAX_BINS],
    pub _pad: [u8; 3],
}

const _: () = assert!(std::mem::size_of::<FeatureMasksGpu>() == 40_660);

#[repr(C)]
#[derive(Clone, Copy)]
pub struct GpuAudioFeatures {
    pub rms: [f32; RESID_FEAT_MAX_FRAMES],
    pub onset_rms_fine: [f32; RESID_FEAT_MAX_EFRAMES],
    pub onset_spec_fine: [f32; RESID_FEAT_MAX_SFRAMES * 9],
    pub onset_flux_seq: [f32; RESID_FEAT_MAX_SFRAMES],
    pub att_erb_seq: [f32; RESID_FEAT_MAX_ATT_SLICE * 24],
    pub att_harm: [f32; 16],
    pub early_harm: [f32; 16],
    pub sust_harm_early: [f32; 16],
    pub sust_harm_late: [f32; 16],
    pub sust_harm_flicker: [f32; 16],
    pub rel_harm: [f32; 16],
    pub att_erb: [f32; 24],
    pub sust_erb: [f32; 24],
    pub sust_erb_early: [f32; 24],
    pub sust_erb_late: [f32; 24],
    pub rel_erb: [f32; 24],
    pub erb_grid_16x24: [f32; 16 * 24],
    pub early_decay_curve: [f32; 15],
    pub chroma_vec: [f32; 12],
    pub sust_fine_spec: [f32; 48],
    pub raw_rms: f32,
    pub raw_peak: f32,
    pub env_peak: f32,
    pub onset_rise_ms: f32,
    pub onset_post_flux_rms: f32,
    pub onset_post_flux_peak: f32,
    pub sust_early_rms: f32,
    pub sust_late_rms: f32,
    pub rel_rms: f32,
    pub rel_late_rms: f32,
    pub spec_roughness: f32,
    pub amp_roughness: f32,
    pub am_mod_fast: f32,
    pub am_mod_slow: f32,
    pub fine_am_ring: f32,
    pub tick_spec_flux: f32,
    pub sust_vib_cents: f32,
    pub max_win_vib_cents: f32,
    pub late_vib_cents: f32,
    pub fast_vib_cents: f32,
    pub vib_rate_hz: f32,
    pub p95_pitch_dev_cents: f32,
    pub sub_rumble: f32,
    pub interharm_ratio: f32,
    pub interharm_peak: f32,
    pub early_flatness: f32,
    pub sust_flatness: f32,
    pub early_band_flatness: f32,
    pub sust_band_flatness: f32,
    pub early_crest: f32,
    pub sust_crest: f32,
    pub early_acf: f32,
    pub sust_acf: f32,
    pub att_centroid: f32,
    pub early_centroid: f32,
    pub sust_centroid: f32,
    pub centroid_drop: f32,
    pub max_interior_spike: f32,
    pub max_interior_step: f32,
    pub mean_interior_step: f32,
    pub max_interior_spec_jump: f32,
    pub max_interior_hf_erb_burst: f32,
    pub max_interior_full_erb_burst: f32,
    pub max_interior_up_erb_jump: f32,
    pub max_interior_hf_burst: f32,
    pub max_interior_sample_click: f32,
    pub max_interior_dc_thump: f32,
    pub max_interior_erb_notch: f32,
    pub tonal_pitch_st: f32,
    pub tonal_strength: f32,
    pub early_pitch_dev_st: f32,
    pub rise_frame: i32,
    pub n_sframes: i32,
    pub att_slice_len: i32,
    pub early_decay_len: i32,
    pub gate_frames: i32,
    pub n_frames: i32,
    pub n_eframes: i32,
    pub max_interior_rms_dropout: f32,
    pub max_dc_offset: f32,
    pub fine_am_rms_lo: f32,
    pub fine_am_rms_mid: f32,
    pub fine_am_rms_hi: f32,
    pub fine_am_pk_lo: f32,
    pub fine_am_pk_mid: f32,
    pub fine_am_pk_hi: f32,
}

const _: () = assert!(std::mem::size_of::<GpuAudioFeatures>() == 14_740);

impl Default for GpuAudioFeatures {
    fn default() -> Self {
        unsafe { std::mem::zeroed() }
    }
}

impl GpuAudioFeatures {
    pub fn to_audio_features(&self) -> AudioFeatures {
        let nf = (self.n_frames as usize).clamp(1, RESID_FEAT_MAX_FRAMES);
        let rms = self.rms[..nf].to_vec();
        let rms_db = rms
            .iter()
            .map(|&r| (((20.0 * r.max(1e-4).log10()).clamp(-42.0, 3.0)) + 42.0) / 45.0)
            .collect();
        let ne = (self.n_eframes as usize).min(RESID_FEAT_MAX_EFRAMES);
        let ns = (self.n_sframes as usize).min(RESID_FEAT_MAX_SFRAMES);
        let att_sl = (self.att_slice_len as usize).min(RESID_FEAT_MAX_ATT_SLICE);
        let ed_len = (self.early_decay_len as usize).min(15);
        let mut early_decay_curve = [0.0f32; 15];
        early_decay_curve[..ed_len].copy_from_slice(&self.early_decay_curve[..ed_len]);

        AudioFeatures {
            rms,
            rms_db,
            raw_rms: self.raw_rms,
            raw_peak: self.raw_peak,
            env_peak: self.env_peak,
            rise_frame: self.rise_frame.max(0) as usize,
            onset_rms_fine: self.onset_rms_fine[..ne].to_vec(),
            onset_rise_ms: self.onset_rise_ms,
            onset_spec_fine: self.onset_spec_fine[..ns * 9].to_vec(),
            n_sframes: ns,
            onset_flux_seq: self.onset_flux_seq[..ns.saturating_sub(1)].to_vec(),
            onset_post_flux_rms: self.onset_post_flux_rms,
            onset_post_flux_peak: self.onset_post_flux_peak,
            sust_early_rms: self.sust_early_rms,
            sust_late_rms: self.sust_late_rms,
            rel_rms: self.rel_rms,
            rel_late_rms: self.rel_late_rms,
            att_erb_seq: self.att_erb_seq[..att_sl * 24].to_vec(),
            att_slice_len: att_sl,
            att_harm: self.att_harm,
            early_harm: self.early_harm,
            sust_harm_early: self.sust_harm_early,
            sust_harm_late: self.sust_harm_late,
            sust_harm_flicker: self.sust_harm_flicker,
            rel_harm: self.rel_harm,
            att_erb: self.att_erb,
            sust_erb: self.sust_erb,
            sust_erb_early: self.sust_erb_early,
            sust_erb_late: self.sust_erb_late,
            rel_erb: self.rel_erb,
            erb_grid_16x24: self.erb_grid_16x24,
            spec_roughness: self.spec_roughness,
            amp_roughness: self.amp_roughness,
            am_mod_fast: self.am_mod_fast,
            am_mod_slow: self.am_mod_slow,
            fine_am_ring: self.fine_am_ring,
            fine_am_rms_lo: self.fine_am_rms_lo,
            fine_am_rms_mid: self.fine_am_rms_mid,
            fine_am_rms_hi: self.fine_am_rms_hi,
            fine_am_pk_lo: self.fine_am_pk_lo,
            fine_am_pk_mid: self.fine_am_pk_mid,
            fine_am_pk_hi: self.fine_am_pk_hi,
            tick_spec_flux: self.tick_spec_flux,
            sust_vib_cents: self.sust_vib_cents,
            max_win_vib_cents: self.max_win_vib_cents,
            late_vib_cents: self.late_vib_cents,
            fast_vib_cents: self.fast_vib_cents,
            vib_rate_hz: self.vib_rate_hz,
            p95_pitch_dev_cents: self.p95_pitch_dev_cents,
            sub_rumble: self.sub_rumble,
            interharm_ratio: self.interharm_ratio,
            interharm_peak: self.interharm_peak,
            early_flatness: self.early_flatness,
            sust_flatness: self.sust_flatness,
            early_band_flatness: self.early_band_flatness,
            sust_band_flatness: self.sust_band_flatness,
            early_crest: self.early_crest,
            sust_crest: self.sust_crest,
            early_acf: self.early_acf,
            sust_acf: self.sust_acf,
            att_centroid: self.att_centroid,
            early_centroid: self.early_centroid,
            sust_centroid: self.sust_centroid,
            centroid_drop: self.centroid_drop,
            early_decay_curve,
            early_decay_len: ed_len,
            max_interior_spike: self.max_interior_spike,
            max_interior_step: self.max_interior_step,
            mean_interior_step: self.mean_interior_step,
            max_interior_spec_jump: self.max_interior_spec_jump,
            max_interior_hf_erb_burst: self.max_interior_hf_erb_burst,
            max_interior_full_erb_burst: self.max_interior_full_erb_burst,
            max_interior_up_erb_jump: self.max_interior_up_erb_jump,
            max_interior_hf_burst: self.max_interior_hf_burst,
            max_interior_sample_click: self.max_interior_sample_click,
            max_interior_dc_thump: self.max_interior_dc_thump,
            max_dc_offset: self.max_dc_offset,
            max_interior_erb_notch: self.max_interior_erb_notch,
            max_interior_rms_dropout: self.max_interior_rms_dropout,
            chroma_vec: self.chroma_vec,
            sust_fine_spec: self.sust_fine_spec,
            tonal_pitch_st: self.tonal_pitch_st,
            tonal_strength: self.tonal_strength,
            early_pitch_dev_st: self.early_pitch_dev_st,
            gate_frames: self.gate_frames.max(0) as usize,
            n_frames: nf,
        }
    }

    pub fn from_audio_features(af: &AudioFeatures) -> Box<Self> {
        let mut dst = Box::new(Self::default());
        let nf = af.rms.len().min(RESID_FEAT_MAX_FRAMES);
        dst.rms[..nf].copy_from_slice(&af.rms[..nf]);
        let ne = af.onset_rms_fine.len().min(RESID_FEAT_MAX_EFRAMES);
        dst.onset_rms_fine[..ne].copy_from_slice(&af.onset_rms_fine[..ne]);
        let ns = af.n_sframes.min(RESID_FEAT_MAX_SFRAMES);
        let ns_spec = af.onset_spec_fine.len().min(ns * 9);
        dst.onset_spec_fine[..ns_spec].copy_from_slice(&af.onset_spec_fine[..ns_spec]);
        let n_flux = af.onset_flux_seq.len().min(RESID_FEAT_MAX_SFRAMES);
        dst.onset_flux_seq[..n_flux].copy_from_slice(&af.onset_flux_seq[..n_flux]);
        let att_sl = af.att_slice_len.min(RESID_FEAT_MAX_ATT_SLICE);
        let att_n = af.att_erb_seq.len().min(att_sl * 24);
        dst.att_erb_seq[..att_n].copy_from_slice(&af.att_erb_seq[..att_n]);

        dst.att_harm = af.att_harm;
        dst.early_harm = af.early_harm;
        dst.sust_harm_early = af.sust_harm_early;
        dst.sust_harm_late = af.sust_harm_late;
        dst.sust_harm_flicker = af.sust_harm_flicker;
        dst.rel_harm = af.rel_harm;
        dst.att_erb = af.att_erb;
        dst.sust_erb = af.sust_erb;
        dst.sust_erb_early = af.sust_erb_early;
        dst.sust_erb_late = af.sust_erb_late;
        dst.rel_erb = af.rel_erb;
        dst.erb_grid_16x24 = af.erb_grid_16x24;
        let ed_len = af.early_decay_len.min(15);
        dst.early_decay_curve[..ed_len].copy_from_slice(&af.early_decay_curve[..ed_len]);
        dst.chroma_vec = af.chroma_vec;
        dst.sust_fine_spec = af.sust_fine_spec;

        dst.raw_rms = af.raw_rms;
        dst.raw_peak = af.raw_peak;
        dst.env_peak = af.env_peak;
        dst.onset_rise_ms = af.onset_rise_ms;
        dst.onset_post_flux_rms = af.onset_post_flux_rms;
        dst.onset_post_flux_peak = af.onset_post_flux_peak;
        dst.sust_early_rms = af.sust_early_rms;
        dst.sust_late_rms = af.sust_late_rms;
        dst.rel_rms = af.rel_rms;
        dst.rel_late_rms = af.rel_late_rms;
        dst.spec_roughness = af.spec_roughness;
        dst.amp_roughness = af.amp_roughness;
        dst.am_mod_fast = af.am_mod_fast;
        dst.am_mod_slow = af.am_mod_slow;
        dst.fine_am_ring = af.fine_am_ring;
        dst.fine_am_rms_lo = af.fine_am_rms_lo;
        dst.fine_am_rms_mid = af.fine_am_rms_mid;
        dst.fine_am_rms_hi = af.fine_am_rms_hi;
        dst.fine_am_pk_lo = af.fine_am_pk_lo;
        dst.fine_am_pk_mid = af.fine_am_pk_mid;
        dst.fine_am_pk_hi = af.fine_am_pk_hi;
        dst.tick_spec_flux = af.tick_spec_flux;
        dst.sust_vib_cents = af.sust_vib_cents;
        dst.max_win_vib_cents = af.max_win_vib_cents;
        dst.late_vib_cents = af.late_vib_cents;
        dst.fast_vib_cents = af.fast_vib_cents;
        dst.vib_rate_hz = af.vib_rate_hz;
        dst.p95_pitch_dev_cents = af.p95_pitch_dev_cents;
        dst.sub_rumble = af.sub_rumble;
        dst.interharm_ratio = af.interharm_ratio;
        dst.interharm_peak = af.interharm_peak;
        dst.early_flatness = af.early_flatness;
        dst.sust_flatness = af.sust_flatness;
        dst.early_band_flatness = af.early_band_flatness;
        dst.sust_band_flatness = af.sust_band_flatness;
        dst.early_crest = af.early_crest;
        dst.sust_crest = af.sust_crest;
        dst.early_acf = af.early_acf;
        dst.sust_acf = af.sust_acf;
        dst.att_centroid = af.att_centroid;
        dst.early_centroid = af.early_centroid;
        dst.sust_centroid = af.sust_centroid;
        dst.centroid_drop = af.centroid_drop;
        dst.max_interior_spike = af.max_interior_spike;
        dst.max_interior_step = af.max_interior_step;
        dst.mean_interior_step = af.mean_interior_step;
        dst.max_interior_spec_jump = af.max_interior_spec_jump;
        dst.max_interior_hf_erb_burst = af.max_interior_hf_erb_burst;
        dst.max_interior_full_erb_burst = af.max_interior_full_erb_burst;
        dst.max_interior_up_erb_jump = af.max_interior_up_erb_jump;
        dst.max_interior_hf_burst = af.max_interior_hf_burst;
        dst.max_interior_sample_click = af.max_interior_sample_click;
        dst.max_interior_dc_thump = af.max_interior_dc_thump;
        dst.max_dc_offset = af.max_dc_offset;
        dst.max_interior_erb_notch = af.max_interior_erb_notch;
        dst.max_interior_rms_dropout = af.max_interior_rms_dropout;
        dst.tonal_pitch_st = af.tonal_pitch_st;
        dst.tonal_strength = af.tonal_strength;
        dst.early_pitch_dev_st = af.early_pitch_dev_st;

        dst.rise_frame = af.rise_frame as i32;
        dst.n_sframes = ns as i32;
        dst.att_slice_len = att_sl as i32;
        dst.early_decay_len = ed_len as i32;
        dst.gate_frames = af.gate_frames as i32;
        dst.n_frames = af.n_frames.min(RESID_FEAT_MAX_FRAMES) as i32;
        dst.n_eframes = ne as i32;
        dst
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct PatchLossJobGpu {
    pub feat_idx: u32,
    pub ref_idx: u32,
    pub vel_dyn: f32,
    pub brightness: f32,
    pub static_pitch_loss: f32,
    pub genome_ad: u8,
    pub genome_gatetimer: u8,
    pub multispeed: u8,
    pub flags: u8,
}

const _: () = assert!(std::mem::size_of::<PatchLossJobGpu>() == 24);

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct SharedFilterJobSpecGpu {
    pub idx1: i32,
    pub idx2: i32,
    pub idx3: i32,
    pub flags: u32,
    pub gain1: f32,
    pub gain2: f32,
    pub gain3: f32,
    pub n_frames: i32,
}

const _: () = assert!(std::mem::size_of::<SharedFilterJobSpecGpu>() == 32);

/// Persistent handle to reference `GpuAudioFeatures` cached in GPU VRAM (`upload_ref_features`).
/// Keeps its backing GPU buffer alive via `Arc<OwnedGpuBuf>` until all holders drop.
#[derive(Clone, Debug)]
pub struct RefFeaturesHandle {
    pub(crate) d_ptr: u64,
    pub(crate) len: usize,
    pub(crate) ref_feats: std::sync::Arc<Vec<AudioFeatures>>,
    #[cfg(windows)]
    pub(crate) _buf: std::sync::Arc<OwnedGpuBuf>,
}

impl RefFeaturesHandle {
    pub fn len(&self) -> usize {
        self.len
    }
    pub fn is_empty(&self) -> bool {
        self.len == 0
    }
    pub fn as_features(&self) -> &[AudioFeatures] {
        &self.ref_feats
    }
}

/// Persistent GPU VRAM buffer holding pre-filter dry voice waveforms (`render_dry_batch_to_vram`).
/// Frees its VRAM allocation back to the CUDA pool / driver immediately on Drop.
#[derive(Debug)]
pub struct VramDryBuffer {
    pub(crate) d_dry: u64,
    #[allow(dead_code)]
    pub(crate) d_ep: u64,
    pub count: usize,
    pub n_dry_samples: usize,
    pub sample_rate: u32,
    pub aa_decimation: bool,
    pub env_peaks: Vec<f32>,
    #[cfg(windows)]
    pub(crate) _dry_buf: OwnedGpuBuf,
    #[cfg(windows)]
    pub(crate) _ep_buf: OwnedGpuBuf,
}

/// Descriptor for one rendered note in `resid_fp_shared_filter_batch` (2V or 3V on 1 SID chip).
#[derive(Clone, Debug)]
pub struct SharedFilterJob {
    pub idx1: usize,
    pub idx2: usize,
    pub idx3: Option<usize>,
    pub gain1: f32,
    pub gain2: f32,
    pub gain3: f32,
    pub frame_cut: Vec<u8>,
    pub frame_res: Vec<u8>,
    pub frame_fmode: Vec<u8>,
    pub voice_filt_mask: u8,
    pub has_filter: bool,
    pub trim_test_f0: bool,
    pub midi_pitch: i32,
    pub gate_sec: Option<f64>,
    pub env_peak: f32,
}

// ============================================================================
// Phase 3B / 5B POD Types & VRAM Handles
// ============================================================================

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct MixStftSpecGpu {
    pub lib_idx: u32,
    pub fixed_idx: u32,
    pub ref_idx: u32,
    pub mask_idx: u32,
    pub layer_gain: f32,
    pub inv_gain: f32,
    pub fixed_peak: f32,
    pub layer_peak: f32,
    pub vel_dyn: f32,
    pub brightness: f32,
    pub static_pitch_loss: f32,
    pub gate_sec: f32,
    pub pre_norm_raw_peak: f32,
    pub genome_ad: u8,
    pub genome_gatetimer: u8,
    pub multispeed: u8,
    pub flags: u8,
}

const _: () = assert!(std::mem::size_of::<MixStftSpecGpu>() == 56);

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct AnalyticFilterJobGpu {
    pub dry_idx: u32,
    pub filt_idx: u32,
    pub ref_idx: u32,
    pub mask_idx: u32,
    pub vel_dyn: f32,
    pub brightness: f32,
    pub static_pitch_loss: f32,
    pub gate_sec: f32,
    pub env_peak: f32,
    pub genome_ad: u8,
    pub genome_gatetimer: u8,
    pub multispeed: u8,
    pub flags: u8,
    pub n_filt_frames: i32,
}

const _: () = assert!(std::mem::size_of::<AnalyticFilterJobGpu>() == 44);

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct DrumFftConfigGpu {
    pub i0: i32,
    pub copy_len: i32,
    pub fft_len: i32,
    pub n_bins: i32,
    pub b_30_0: i32,
    pub b_30_1: i32,
    pub b_mh_0: i32,
    pub b_mh_1: i32,
    pub b_lo_0: i32,
    pub b_lo_1: i32,
    pub b_mid_0: i32,
    pub b_mid_1: i32,
    pub b_hi_0: i32,
    pub b_hi_1: i32,
    pub b_chat_hf_0: i32,
    pub b_chat_hf_1: i32,
    pub b_chat_flat_0: i32,
    pub b_chat_flat_1: i32,
    pub df: f32,
    pub erb_b0: [i32; 24],
    pub erb_b1: [i32; 24],
    pub chat_b0: [i32; 8],
    pub chat_b1: [i32; 8],
    pub log48_mode: [u8; 48],
    pub log48_a: [i32; 48],
    pub log48_b: [i32; 48],
    pub log48_f: [f32; 48],
}

impl Default for DrumFftConfigGpu {
    fn default() -> Self {
        unsafe { std::mem::zeroed() }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct DrumMasksGpu {
    pub sr: u32,
    pub n_samples: i32,
    pub hop10: i32,
    pub chat_n_frames: i32,
    pub hop5: i32,
    pub hf5_n_frames: i32,
    pub hop20: i32,
    pub hop_far: i32,
    pub start_far: i32,
    pub has_far_tail: i32,
    pub fine_max_n: i32,
    pub fine_step: i32,
    pub traj_max_n: i32,
    pub traj_fft_len: i32,
    pub cfg: [DrumFftConfigGpu; 8],
}

const _: () = assert!(std::mem::size_of::<DrumMasksGpu>() == 7704);

impl Default for DrumMasksGpu {
    fn default() -> Self {
        unsafe { std::mem::zeroed() }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct DrumRefFeaturesGpu {
    pub peak: f32,
    pub erb_trans: [f32; 24],
    pub erb_body: [f32; 24],
    pub erb_tail: [f32; 24],
    pub fine_spec_db: [f32; 48],
    pub env_curve: [f32; 20],
    pub far_tail_curve: [f32; 6],
    pub has_far_tail: i32,
    pub centroid_trans: f32,
    pub centroid_body: f32,
    pub flatness_trans: f32,
    pub flatness_body: f32,
    pub crest_trans: f32,
    pub crest_body: f32,
    pub band_ratios: [f32; 3],
    pub decay_ratio: f32,
    pub am_chatter: f32,
    pub hf_band_chatter: f32,
    pub fine_mod_ring: f32,
    pub f0_curve: [f32; 8],
    pub centroid_curve: [f32; 8],
    pub sr: u32,
    pub n_samples: i32,
    pub hf5_chatter: f32,
    pub short_flat_p20: f32,
    pub _pad_hf5: [f32; 3],
}

const _: () = assert!(std::mem::size_of::<DrumRefFeaturesGpu>() == 736);

impl Default for DrumRefFeaturesGpu {
    fn default() -> Self {
        unsafe { std::mem::zeroed() }
    }
}

impl DrumRefFeaturesGpu {
    pub fn from_drum_features(af: &DrumAudioFeatures, sr: u32, n_samples: usize) -> Self {
        let (far_tail_curve, has_far_tail) = match af.far_tail_curve {
            Some(ft) => (ft, 1),
            None => ([0.0; 6], 0),
        };
        Self {
            peak: af.peak,
            erb_trans: af.erb_trans,
            erb_body: af.erb_body,
            erb_tail: af.erb_tail,
            fine_spec_db: af.fine_spec_db,
            env_curve: af.env_curve,
            far_tail_curve,
            has_far_tail,
            centroid_trans: af.centroid_trans,
            centroid_body: af.centroid_body,
            flatness_trans: af.flatness_trans,
            flatness_body: af.flatness_body,
            crest_trans: af.crest_trans,
            crest_body: af.crest_body,
            band_ratios: af.band_ratios,
            decay_ratio: af.decay_ratio,
            am_chatter: af.am_chatter,
            hf_band_chatter: af.hf_band_chatter,
            fine_mod_ring: af.fine_mod_ring,
            f0_curve: af.f0_curve,
            centroid_curve: af.centroid_curve,
            sr,
            n_samples: n_samples as i32,
            hf5_chatter: af.hf5_chatter,
            short_flat_p20: af.short_flat_p20,
            _pad_hf5: [0.0; 3],
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct DrumLossJobGpu {
    pub wav_idx: u32,
    pub ref_idx: u32,
    pub tonal_noise_pen: f32,
    pub _pad: u32,
}

const _: () = assert!(std::mem::size_of::<DrumLossJobGpu>() == 16);

/// Persistent GPU VRAM bank of complex main-STFT spectra (`float2[count * n_frames * n_bins]`),
/// per-frame RMS (`float[count * n_frames]`), and `(raw_rms, raw_peak)`.
/// Frees its VRAM allocation back to the CUDA pool / driver immediately on Drop.
#[derive(Debug)]
pub struct VramStftBank {
    pub(crate) d_stft: u64,
    #[allow(dead_code)]
    pub(crate) d_rms_env: u64,
    pub(crate) d_raw_stats: u64,
    pub count: usize,
    pub n_frames: usize,
    pub n_bins: usize,
    pub m_main: usize,
    pub sample_rate: u32,
    pub n_out_samples: usize,
    pub has_extfilt: bool,
    pub env_peaks: Vec<f32>,
    pub raw_stats: Vec<f32>,
    pub raw_peaks: Vec<f32>,
    #[cfg(windows)]
    pub(crate) _stft_buf: OwnedGpuBuf,
    #[cfg(windows)]
    pub(crate) _rms_buf: OwnedGpuBuf,
    #[cfg(windows)]
    pub(crate) _stats_buf: OwnedGpuBuf,
}

/// Persistent handle to drum reference `DrumRefFeaturesGpu` + `DrumMasksGpu` cached in GPU VRAM.
/// Keeps its backing GPU buffers alive via `Arc<OwnedGpuBuf>` until all holders drop.
#[derive(Clone, Debug)]
pub struct RefDrumHandle {
    pub(crate) d_refs: u64,
    pub(crate) d_masks: u64,
    pub(crate) len: usize,
    pub sample_rate: u32,
    pub n_samples: usize,
    pub(crate) ref_flat_b: Vec<f32>,
    #[cfg(windows)]
    pub(crate) _refs_buf: std::sync::Arc<OwnedGpuBuf>,
    #[cfg(windows)]
    pub(crate) _masks_buf: std::sync::Arc<OwnedGpuBuf>,
}

impl RefDrumHandle {
    pub fn len(&self) -> usize {
        self.len
    }
    pub fn is_empty(&self) -> bool {
        self.len == 0
    }
}

#[cfg(windows)]
pub(super) fn build_drum_fft_config_gpu(sr: u32, _n: usize, i0: usize, copy_len: usize, fft_len: usize) -> DrumFftConfigGpu {
    let tbl = crate::drums::DrumBinTables::new(sr, fft_len);
    let n_bins = fft_len / 2 + 1;
    let mut erb_b0 = [0i32; 24];
    let mut erb_b1 = [0i32; 24];
    for bi in 0..24 {
        erb_b0[bi] = tbl.erb_ranges[bi].0 as i32;
        erb_b1[bi] = tbl.erb_ranges[bi].1 as i32;
    }
    let mut chat_b0 = [0i32; 8];
    let mut chat_b1 = [0i32; 8];
    for bi in 0..8 {
        chat_b0[bi] = tbl.chatter_band_ranges[bi].0 as i32;
        chat_b1[bi] = tbl.chatter_band_ranges[bi].1 as i32;
    }
    let mut log48_mode = [0u8; crate::drums::FINE_SPEC_BINS];
    let mut log48_a = [0i32; crate::drums::FINE_SPEC_BINS];
    let mut log48_b = [0i32; crate::drums::FINE_SPEC_BINS];
    let mut log48_f = [0.0f32; crate::drums::FINE_SPEC_BINS];
    for (bi, &m) in tbl.log48_maps.iter().enumerate() {
        match m {
            crate::drums::Log48Map::Empty => {}
            crate::drums::Log48Map::Range(a, b, f) => {
                log48_mode[bi] = 1;
                log48_a[bi] = a as i32;
                log48_b[bi] = b as i32;
                log48_f[bi] = f;
            }
            crate::drums::Log48Map::Interp(a, b, f) => {
                log48_mode[bi] = 2;
                log48_a[bi] = a as i32;
                log48_b[bi] = b as i32;
                log48_f[bi] = f;
            }
        }
    }

    DrumFftConfigGpu {
        i0: i0 as i32,
        copy_len: copy_len as i32,
        fft_len: fft_len as i32,
        n_bins: n_bins as i32,
        b_30_0: tbl.b_30_0 as i32,
        b_30_1: tbl.b_30_1 as i32,
        b_mh_0: tbl.b_mh_0 as i32,
        b_mh_1: tbl.b_mh_1 as i32,
        b_lo_0: tbl.b_lo_0 as i32,
        b_lo_1: tbl.b_lo_1 as i32,
        b_mid_0: tbl.b_mid_0 as i32,
        b_mid_1: tbl.b_mid_1 as i32,
        b_hi_0: tbl.b_hi_0 as i32,
        b_hi_1: tbl.b_hi_1 as i32,
        b_chat_hf_0: tbl.b_chat_hf_0 as i32,
        b_chat_hf_1: tbl.b_chat_hf_1 as i32,
        b_chat_flat_0: tbl.b_chat_flat_0 as i32,
        b_chat_flat_1: tbl.b_chat_flat_1 as i32,
        df: tbl.df as f32,
        erb_b0,
        erb_b1,
        chat_b0,
        chat_b1,
        log48_mode,
        log48_a,
        log48_b,
        log48_f,
    }
}

#[cfg(windows)]
pub(super) fn build_drum_masks_gpu(sr: u32, n: usize) -> Box<DrumMasksGpu> {
    let win_cfg = |s0_ms: f64, s1_ms: f64| -> DrumFftConfigGpu {
        let i0 = ((s0_ms * 1e-3 * sr as f64).round() as usize).min(n);
        let i1 = ((s1_ms * 1e-3 * sr as f64).round() as usize).min(n);
        let raw_len = i1.saturating_sub(i0);
        let eff_len = if raw_len < 64 { 256usize } else { raw_len };
        let fft_len = eff_len.next_power_of_two().clamp(256, 8192);
        let copy_len = raw_len.min(fft_len);
        build_drum_fft_config_gpu(sr, n, i0, copy_len, fft_len)
    };

    let cfg0 = win_cfg(0.0, 42.0);
    let cfg1 = win_cfg(35.0, 165.0);
    let cfg2 = win_cfg(155.0, 380.0);

    let i_end_165 = ((0.165 * sr as f64).round() as usize).min(n);
    let seg_take = i_end_165.max(128).min(n);
    let all_fft_len = seg_take.max(128).next_power_of_two().clamp(128, 8192);
    let cfg3 = build_drum_fft_config_gpu(sr, n, 0, seg_take.min(all_fft_len), all_fft_len);

    let hop10 = ((0.010 * sr as f64).round() as usize).max(1);
    let chat_n_frames = (n / hop10).min(RESID_DRUM_MAX_CHAT_FRAMES);
    let chat_win = hop10.next_power_of_two().clamp(256, 1024);
    let cfg4 = build_drum_fft_config_gpu(sr, n, 0, hop10.min(chat_win), chat_win);

    let hop5 = ((0.005 * sr as f64).round() as usize).max(1);
    let hf5_n_frames = (n / hop5).min(RESID_DRUM_MAX_HF5_FRAMES);
    let hf5_win = hop5.next_power_of_two().clamp(256, 1024);
    let mut cfg7 = build_drum_fft_config_gpu(sr, n, 0, hop5.min(hf5_win), hf5_win);
    {
        let tbl7 = crate::drums::DrumBinTables::new(sr, hf5_win);
        for bi in 0..5 {
            cfg7.chat_b0[bi] = tbl7.hf5_band_ranges[bi].0 as i32;
            cfg7.chat_b1[bi] = tbl7.hf5_band_ranges[bi].1 as i32;
        }
        for bi in 5..8 {
            cfg7.chat_b0[bi] = 0;
            cfg7.chat_b1[bi] = 0;
        }
    }

    let traj_max_n = ((0.70 * sr as f64).round() as usize).min(n);
    let traj_fft_len = (traj_max_n / 5).clamp(512, 2048).next_power_of_two().clamp(512, 2048);
    let cfg5 = build_drum_fft_config_gpu(sr, n, 0, traj_fft_len, traj_fft_len);

    let fine_max_n = ((0.35 * sr as f64).round() as usize).min(n);
    let fine_step = ((fine_max_n.saturating_sub(4096)) / 3).max(2048).max(1);
    let cfg6 = build_drum_fft_config_gpu(sr, n, 0, 4096, 4096);

    let hop20 = ((0.020 * sr as f64).round() as usize).max(1);
    let has_far_tail = if n >= (0.80 * sr as f64).round() as usize { 1 } else { 0 };
    let hop_far = ((0.200 * sr as f64).round() as usize).max(1);
    let start_far = (0.400 * sr as f64).round() as usize;

    Box::new(DrumMasksGpu {
        sr,
        n_samples: n as i32,
        hop10: hop10 as i32,
        chat_n_frames: chat_n_frames as i32,
        hop5: hop5 as i32,
        hf5_n_frames: hf5_n_frames as i32,
        hop20: hop20 as i32,
        hop_far: hop_far as i32,
        start_far: start_far as i32,
        has_far_tail,
        fine_max_n: fine_max_n as i32,
        fine_step: fine_step as i32,
        traj_max_n: traj_max_n as i32,
        traj_fft_len: traj_fft_len as i32,
        cfg: [cfg0, cfg1, cfg2, cfg3, cfg4, cfg5, cfg6, cfg7],
    })
}

pub(super) fn compute_drum_tonal_noise_pen(ref_flat_b: f32, g: &SidGenome) -> f32 {
    crate::drums::compute_drum_tonal_noise_pen(ref_flat_b, g)
}

#[cfg(windows)]
pub(super) fn build_feature_masks_gpu(sr: u32, midi_pitch: i32) -> Result<Box<FeatureMasksGpu>, String> {
    let hop = ((sr as f64 / PAL_FPS).round() as usize).max(1);
    let win_len = hop * 2;
    let src = crate::loss::get_feature_masks(sr, win_len, midi_pitch);
    if win_len > RESID_FEAT_MAX_WIN_LEN || src.fft_len > RESID_FEAT_MAX_M_MAIN || src.n_bins > RESID_FEAT_MAX_BINS {
        return Err(format!(
            "Sample rate {sr} exceeds CUDA feature extraction win_len={win_len} / m_main={}",
            src.fft_len
        ));
    }
    if src.s_win > RESID_FEAT_MAX_S_WIN || src.s_fft_len > RESID_FEAT_MAX_M_SHORT {
        return Err(format!(
            "Short window s_win={} / m_short={} exceeds CUDA limits",
            src.s_win, src.s_fft_len
        ));
    }
    if src.v_win > RESID_FEAT_MAX_V_WIN {
        return Err(format!("Vibrato window v_win={} exceeds CUDA limit", src.v_win));
    }

    let mut masks: Box<FeatureMasksGpu> = unsafe { Box::new(std::mem::zeroed()) };
    masks.sr = sr;
    masks.hop = src.hop as i32;
    masks.win_len = src.win_len as i32;
    masks.n_bins = src.n_bins as i32;
    masks.m_main = src.fft_len as i32;
    masks.s_win = src.s_win as i32;
    masks.s_hop = src.s_hop as i32;
    masks.s_nbins = src.s_nbins as i32;
    masks.m_short = src.s_fft_len as i32;
    masks.e_win = src.e_win as i32;
    masks.e_hop = src.e_hop as i32;
    masks.v_win = src.v_win as i32;
    masks.v_fft_len = src.v_fft_len as i32;
    for i in 0..5 {
        masks.v_lo_b[i] = src.v_lo_b[i] as i32;
        masks.v_hi_b[i] = src.v_hi_b[i] as i32;
    }
    masks.vib_valid = i32::from(src.vib_valid);
    masks.has_sub = i32::from(src.has_sub);
    masks.has_inter = i32::from(src.has_inter);
    masks.flat_b0 = src.flat_b0 as i32;
    masks.flat_b1 = src.flat_b1 as i32;
    masks.f0 = src.f0 as f32;
    masks.dc_max_hz = src.dc_max_hz;

    for i in 0..16 {
        match src.harm_bin_ranges[i] {
            Some((b0, b1)) => {
                masks.harm_b0[i] = b0 as i32;
                masks.harm_b1[i] = b1 as i32;
            }
            None => {
                masks.harm_b0[i] = -1;
                masks.harm_b1[i] = -1;
            }
        }
        masks.harm_weights[i] = src.harm_weights[i];
    }
    for i in 0..24 {
        masks.erb_b0[i] = src.erb_bin_ranges[i].0 as i32;
        masks.erb_b1[i] = src.erb_bin_ranges[i].1 as i32;
    }
    for i in 0..9 {
        masks.s_band_b0[i] = src.s_band_ranges[i].0 as i32;
        masks.s_band_b1[i] = src.s_band_ranges[i].1 as i32;
    }
    masks.erb_error_weights = crate::loss::ERB_CONSTS.error_weights;
    masks.short_weights = crate::loss::ERB_CONSTS.short_weights;

    masks.window[..win_len].copy_from_slice(&src.window[..win_len]);
    masks.s_window[..src.s_win].copy_from_slice(&src.s_window[..src.s_win]);
    masks.v_hann[..src.v_win].copy_from_slice(&src.v_hann[..src.v_win]);
    masks.freqs[..src.n_bins].copy_from_slice(&src.freqs[..src.n_bins]);
    for b in 0..src.n_bins {
        masks.sub_mask[b] = u8::from(src.sub_mask[b]);
        masks.interharm_mask[b] = u8::from(src.interharm_mask[b]);
        masks.valid_f_mask[b] = u8::from(src.valid_f_mask[b]);
        masks.chroma_cls[b] = src.bin_to_chroma[b].0;
        masks.chroma_w[b] = src.bin_to_chroma[b].1;
        masks.fine48_bin[b] = src.bin_to_fine48[b];
    }
    masks.fine48_bin[src.n_bins..].fill(-1);
    masks.chroma_cls[src.n_bins..].fill(255);

    Ok(masks)
}

/// Byte-for-byte mirror of `struct ChipTablesGpu` in `cuda/resid_fp_types.h`.
#[repr(C)]
pub struct ChipTablesGpu {
    pub dac: [f32; 12],
    pub env_dac: [f32; 256],
    pub wftable: [f32; 11 * 4096],
    pub wave_zero: f32,
    pub voice_dc: f32,
    pub nonlinearity: f32,
    pub is_6581: i32,
}

const _: () = assert!(std::mem::size_of::<ChipTablesGpu>() == 181_312);

impl ChipTablesGpu {
    pub fn from_chip_tables(src: &ChipTables) -> Box<Self> {
        let mut gpu = Box::new(Self {
            dac: src.dac,
            env_dac: src.env_dac,
            wftable: [0.0f32; 11 * 4096],
            wave_zero: src.wave_zero,
            voice_dc: src.voice_dc,
            nonlinearity: src.nonlinearity,
            is_6581: if src.is_6581 { 1 } else { 0 },
        });
        for row in 0..11 {
            let off = row * 4096;
            gpu.wftable[off..off + 4096].copy_from_slice(&src.wftable[row]);
        }
        gpu
    }
}

/// Per-note RingMod/HardSync frequency-ratio sweep parameters matching `ModParamsGpu` (12 bytes POD).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct ModParamsGpu {
    pub ring_mod_ratio: f32,
    pub mod_ratio_end: f32,
    pub mod_sweep_ticks: u8,
    pub _pad: [u8; 3],
}

impl Default for ModParamsGpu {
    fn default() -> Self {
        Self {
            ring_mod_ratio: 1.0,
            mod_ratio_end: 0.0,
            mod_sweep_ticks: 0,
            _pad: [0; 3],
        }
    }
}

const _: () = assert!(std::mem::size_of::<ModParamsGpu>() == 12);
const _: () = assert!(std::mem::align_of::<ModParamsGpu>() == 4);
const _: () = assert!(std::mem::offset_of!(ModParamsGpu, ring_mod_ratio) == 0);
const _: () = assert!(std::mem::offset_of!(ModParamsGpu, mod_ratio_end) == 4);
const _: () = assert!(std::mem::offset_of!(ModParamsGpu, mod_sweep_ticks) == 8);

/// Per-note input descriptor for `CudaResidEngine::render_fused_batch`.
#[derive(Clone, Debug)]
pub struct GpuNoteJob {
    pub frame_ctrl: Vec<u8>,
    pub frame_freq: Vec<u16>,
    pub frame_pw: Vec<u16>,
    pub frame_ad: Vec<u8>,
    pub frame_sr: Vec<u8>,
    pub frame_cut: Vec<u8>,
    pub frame_res: Vec<u8>,
    pub frame_fmode: Vec<u8>,
    pub voice_is_filtered: bool,
    pub trim_test_f0: bool,
    pub ring_mod_ratio: f32,
    pub mod_ratio_end: f32,
    pub mod_sweep_ticks: u8,
}

/// Mix specification for GPU Cross-SID layer screening and joint SA:
/// mixes `fixed_wavs[fixed_idx]` + `(layer_vol/15.0) * d_layer_wavs[layer_job_idx]`.
pub struct CrossSidMixSpec {
    pub layer_job_idx: usize,
    pub fixed_idx: usize,
    pub fixed_gain_sum: f32,
    pub layer_vol: u8,
    pub midi_pitch: i32,
    pub gate_sec: Option<f64>,
}

/// Shared timing / chip / normalization config for GPU batch synthesis and evaluation.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct FusedBatchConfig {
    pub sample_rate: u32,
    pub is_6581: bool,
    pub aa_decimation: bool,
    pub n_frames: usize,
    pub samples_per_frame: usize,
    pub n_out_samples: usize,
    pub peak_norm: bool,
}

/// Scalar loss-evaluation flags shared across melodic GPU loss kernels.
#[derive(Clone, Copy, Debug)]
pub struct LossEvalConfig {
    pub brightness: f32,
    pub multispeed: u8,
    pub include_fine_am: bool,
    pub fast_f1_loss: bool,
}

/// Reference + candidate genome inputs for GPU melodic loss evaluation.
pub struct MelodicLossInputs<'a> {
    pub ref_handle: &'a RefFeaturesHandle,
    pub genomes: &'a [SidGenome],
    pub sample_dyns: &'a [f32],
    pub patch_flags: Option<&'a [u32]>,
    pub loss_cfg: LossEvalConfig,
}

/// Note metadata for single-dry filter-grid feature extraction on GPU.
#[derive(Clone, Copy, Debug)]
pub struct SingleDryFilterMeta {
    pub midi_pitch: i32,
    pub gate_sec: Option<f64>,
    pub env_peak: f32,
    pub trim_test_f0: bool,
}

/// Owned per-note metadata payload for coalesced GPU loss micro-batches.
#[derive(Clone, Debug)]
pub struct MicroBatchNotePayload {
    pub midi_pitches: Vec<i32>,
    pub gate_secs: Vec<Option<f64>>,
    pub sample_dyns: Vec<f32>,
    pub patch_flags: Option<Vec<u32>>,
}

/// Inputs for multi-dry filter-grid evaluation on GPU.
/// Tuple of per-frame filter register slices `(cut, res, fmode, voice_filtered)`.
pub type FilterFrameTuple = (Vec<u8>, Vec<u8>, Vec<u8>, bool);

/// Output of fused CUDA waveform batch synthesis `(wavs, env_peaks, raw_peaks)`.
pub type FusedBatchWavs = (Vec<Vec<f32>>, Vec<f32>, Vec<f32>);

pub struct MultiDryFilterInputs<'a> {
    pub dry_wavs: &'a [&'a [f32]],
    pub dry_indices: &'a [i32],
    pub env_peaks: &'a [f32],
    pub trim_f0_per_job: &'a [bool],
    pub midi_pitches: &'a [i32],
    pub gate_secs: &'a [Option<f64>],
    pub filter_frames: &'a [FilterFrameTuple],
}

/// Inputs for Cross-SID layer mix feature/loss evaluation on GPU.
pub struct CrossSidMixInputs<'a> {
    pub layer_jobs: &'a [GpuNoteJob],
    pub fixed_wavs: &'a [&'a [f32]],
    pub fixed_peaks: &'a [f32],
    pub fixed_raw_peaks: &'a [f32],
    pub mixes: &'a [CrossSidMixSpec],
}

/// Inputs for shared single-SID 2V/3V filter evaluation on GPU.
pub struct SharedFilterInputs<'a> {
    pub dry_v1: &'a VramDryBuffer,
    pub dry_v2: &'a VramDryBuffer,
    pub dry_v3: Option<&'a VramDryBuffer>,
    pub shared_jobs: &'a [SharedFilterJob],
}

/// Inputs for analytic 8580 STFT-bank filter-grid evaluation on GPU.
pub struct AnalyticFilterGridInputs<'a> {
    pub dry_bank: &'a VramStftBank,
    pub dry_indices: &'a [i32],
    pub filter_frames: &'a [FilterFrameTuple],
    pub midi_pitches: &'a [i32],
    pub gate_secs: &'a [Option<f64>],
    pub n_frames: usize,
    pub peak_norm: bool,
}

/// Inputs for multi-dry drum filter-grid GPU loss evaluation.
pub struct DrumFilterGridInputs<'a> {
    pub dry_wavs: &'a [&'a [f32]],
    pub dry_indices: &'a [i32],
    pub trim_f0_per_job: &'a [bool],
    pub filter_frames: &'a [FilterFrameTuple],
}

#[cfg(windows)]
#[repr(C)]
#[derive(Clone, Copy, Default)]
pub(super) struct MixSpecGpu {
    pub(super) layer_idx: u32,
    pub(super) fixed_idx: u32,
    pub(super) layer_gain: f32,
    pub(super) inv_gain: f32,
    pub(super) fixed_peak: f32,
    pub(super) fixed_raw_peak: f32,
}

#[cfg(windows)]
#[inline]
pub(super) fn warp_sort_key(job: &GpuNoteJob) -> u32 {
    let mut has_noise = false;
    let mut need_mod = false;
    for &c in &job.frame_ctrl {
        if (c & 0x80) != 0 {
            has_noise = true;
        }
        if (c & 0x06) != 0 {
            need_mod = true;
        }
    }
    let wf0 = job.frame_ctrl.first().copied().unwrap_or(0) >> 4;
    let ad0 = job.frame_ad.first().copied().unwrap_or(0) >> 4;
    ((has_noise as u32) << 25)
        | ((need_mod as u32) << 24)
        | ((job.voice_is_filtered as u32) << 23)
        | ((wf0 as u32) << 19)
        | ((ad0 as u32) << 15)
        | ((job.trim_test_f0 as u32) << 14)
        | ((job.frame_ctrl.len() as u32) & 0x3FFF)
}

#[cfg(windows)]
#[inline]
pub(super) fn optimal_fused_block_dim(batch_size: usize) -> u32 {
    if batch_size >= 3072 {
        32
    } else if batch_size >= 1024 {
        16
    } else {
        1
    }
}

#[cfg(windows)]
#[inline]
pub(super) fn optimal_filter_block_dim(batch_size: usize) -> u32 {
    if batch_size <= 256 {
        1
    } else if batch_size <= 512 {
        4
    } else if batch_size <= 1024 {
        8
    } else if batch_size < 2048 {
        16
    } else {
        32
    }
}

#[cfg(windows)]
#[inline]
pub(super) fn pack_slice_padded<T: Copy>(dst: &mut [T], src: &[T], default_val: T) {
    let copy_len = src.len().min(dst.len());
    if copy_len > 0 {
        dst[..copy_len].copy_from_slice(&src[..copy_len]);
    }
    if copy_len < dst.len() {
        let fill = if copy_len > 0 {
            src[copy_len - 1]
        } else {
            default_val
        };
        dst[copy_len..].fill(fill);
    }
}

#[cfg(windows)]
mod win_types {
    use super::*;
    use std::ffi::c_void;
    use std::sync::Arc;

    #[derive(Default)]
    pub(in crate::cuda_backend) struct HostScratch {
        pub(in crate::cuda_backend) ctrl: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) freq: PinnedHostBuf<u16>,
        pub(in crate::cuda_backend) pw: PinnedHostBuf<u16>,
        pub(in crate::cuda_backend) ad: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) sr: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) cut: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) res: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) fmode: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) flags: PinnedHostBuf<u8>,
        pub(in crate::cuda_backend) mod_params: PinnedHostBuf<ModParamsGpu>,
        pub(in crate::cuda_backend) n_frames: PinnedHostBuf<i32>,
        pub(in crate::cuda_backend) dry_pad: PinnedHostBuf<f32>,
        pub(in crate::cuda_backend) out_flat: Vec<f32>,
        pub(in crate::cuda_backend) ep: PinnedHostBuf<f32>,
        pub(in crate::cuda_backend) raw_pk: PinnedHostBuf<f32>,
        pub(in crate::cuda_backend) mask_indices: Vec<i32>,
        pub(in crate::cuda_backend) dry_indices: Vec<i32>,
        pub(in crate::cuda_backend) gate_sec: Vec<f32>,
        pub(in crate::cuda_backend) patch_flags: Vec<u32>,
        pub(in crate::cuda_backend) loss_jobs: Vec<PatchLossJobGpu>,
        pub(in crate::cuda_backend) out_losses: PinnedHostBuf<f32>,
        pub(in crate::cuda_backend) out_weights: PinnedHostBuf<f32>,
        pub(in crate::cuda_backend) out_fine_am: PinnedHostBuf<f32>,
        pub(in crate::cuda_backend) shared_specs: Vec<SharedFilterJobSpecGpu>,
        pub(in crate::cuda_backend) stft_specs: Vec<MixStftSpecGpu>,
        pub(in crate::cuda_backend) analytic_jobs: Vec<AnalyticFilterJobGpu>,
        pub(in crate::cuda_backend) drum_jobs: Vec<DrumLossJobGpu>,
        pub(in crate::cuda_backend) out_feats: PinnedHostBuf<GpuAudioFeatures>,
    }

    impl HostScratch {
        pub(in crate::cuda_backend) unsafe fn trim_oversized(&mut self, api: &CudaDriverApi) {
            const MAX_HOST_VEC_BYTES: usize = 64 * 1024 * 1024;
            const MAX_PINNED_BYTES: usize = 16 * 1024 * 1024;
            if self.out_flat.capacity().saturating_mul(std::mem::size_of::<f32>()) > MAX_HOST_VEC_BYTES {
                self.out_flat = Vec::new();
            }
            self.dry_pad.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.ctrl.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.freq.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.pw.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.ad.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.sr.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.cut.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.res.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.fmode.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.flags.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.mod_params.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.n_frames.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.ep.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.raw_pk.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.out_losses.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.out_weights.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.out_fine_am.trim_if_oversized(api, MAX_PINNED_BYTES);
            self.out_feats.trim_if_oversized(api, MAX_PINNED_BYTES);
        }

        pub(in crate::cuda_backend) unsafe fn free_pinned(&mut self, api: &CudaDriverApi) {
            self.dry_pad.free(api);
            self.ctrl.free(api);
            self.freq.free(api);
            self.pw.free(api);
            self.ad.free(api);
            self.sr.free(api);
            self.cut.free(api);
            self.res.free(api);
            self.fmode.free(api);
            self.flags.free(api);
            self.mod_params.free(api);
            self.n_frames.free(api);
            self.ep.free(api);
            self.raw_pk.free(api);
            self.out_losses.free(api);
            self.out_weights.free(api);
            self.out_fine_am.free(api);
            self.out_feats.free(api);
        }
    }

    pub(in crate::cuda_backend) struct DeviceScratch {
        pub(in crate::cuda_backend) ctrl: GpuBuffer,
        pub(in crate::cuda_backend) freq: GpuBuffer,
        pub(in crate::cuda_backend) pw: GpuBuffer,
        pub(in crate::cuda_backend) ad: GpuBuffer,
        pub(in crate::cuda_backend) sr: GpuBuffer,
        pub(in crate::cuda_backend) cut: GpuBuffer,
        pub(in crate::cuda_backend) res: GpuBuffer,
        pub(in crate::cuda_backend) fmode: GpuBuffer,
        pub(in crate::cuda_backend) flags: GpuBuffer,
        pub(in crate::cuda_backend) mod_params: GpuBuffer,
        pub(in crate::cuda_backend) n_frames: GpuBuffer,
        pub(in crate::cuda_backend) dry: GpuBuffer,
        pub(in crate::cuda_backend) out: GpuBuffer,
        pub(in crate::cuda_backend) ep: GpuBuffer,
        pub(in crate::cuda_backend) raw_pk: GpuBuffer,
        pub(in crate::cuda_backend) mask_indices: GpuBuffer,
        pub(in crate::cuda_backend) dry_indices: GpuBuffer,
        pub(in crate::cuda_backend) gate_sec: GpuBuffer,
        pub(in crate::cuda_backend) patch_flags: GpuBuffer,
        pub(in crate::cuda_backend) feat_scratch: GpuBuffer,
        pub(in crate::cuda_backend) out_feats: GpuBuffer,
        pub(in crate::cuda_backend) mix_out: GpuBuffer,
        pub(in crate::cuda_backend) mix_ep: GpuBuffer,
        pub(in crate::cuda_backend) mix_raw_pk: GpuBuffer,
        pub(in crate::cuda_backend) mix_specs: GpuBuffer,
        pub(in crate::cuda_backend) loss_jobs: GpuBuffer,
        pub(in crate::cuda_backend) ref_ptrs: GpuBuffer,
        pub(in crate::cuda_backend) out_losses: GpuBuffer,
        pub(in crate::cuda_backend) out_weights: GpuBuffer,
        pub(in crate::cuda_backend) out_fine_am: GpuBuffer,
        pub(in crate::cuda_backend) shared_specs: GpuBuffer,
        pub(in crate::cuda_backend) stft_specs: GpuBuffer,
        pub(in crate::cuda_backend) analytic_jobs: GpuBuffer,
        pub(in crate::cuda_backend) drum_jobs: GpuBuffer,
    }

    impl DeviceScratch {
        pub(in crate::cuda_backend) fn new_stream_scoped(
            stream: CUstream,
            alloc: Arc<GpuAllocator>,
        ) -> Self {
            let mk = || GpuBuffer::new_stream_scoped(stream, Arc::clone(&alloc));
            Self {
                ctrl: mk(),
                freq: mk(),
                pw: mk(),
                ad: mk(),
                sr: mk(),
                cut: mk(),
                res: mk(),
                fmode: mk(),
                flags: mk(),
                mod_params: mk(),
                n_frames: mk(),
                dry: mk(),
                out: mk(),
                ep: mk(),
                raw_pk: mk(),
                mask_indices: mk(),
                dry_indices: mk(),
                gate_sec: mk(),
                patch_flags: mk(),
                feat_scratch: mk(),
                out_feats: mk(),
                mix_out: mk(),
                mix_ep: mk(),
                mix_raw_pk: mk(),
                mix_specs: mk(),
                loss_jobs: mk(),
                ref_ptrs: mk(),
                out_losses: mk(),
                out_weights: mk(),
                out_fine_am: mk(),
                shared_specs: mk(),
                stft_specs: mk(),
                analytic_jobs: mk(),
                drum_jobs: mk(),
            }
        }

        pub(in crate::cuda_backend) unsafe fn free_sync_all(&mut self, api: &CudaDriverApi) -> usize {
            let mut freed = 0usize;
            freed += self.ctrl.free_sync(api);
            freed += self.freq.free_sync(api);
            freed += self.pw.free_sync(api);
            freed += self.ad.free_sync(api);
            freed += self.sr.free_sync(api);
            freed += self.cut.free_sync(api);
            freed += self.res.free_sync(api);
            freed += self.fmode.free_sync(api);
            freed += self.flags.free_sync(api);
            freed += self.mod_params.free_sync(api);
            freed += self.n_frames.free_sync(api);
            freed += self.dry.free_sync(api);
            freed += self.out.free_sync(api);
            freed += self.ep.free_sync(api);
            freed += self.raw_pk.free_sync(api);
            freed += self.mask_indices.free_sync(api);
            freed += self.dry_indices.free_sync(api);
            freed += self.gate_sec.free_sync(api);
            freed += self.patch_flags.free_sync(api);
            freed += self.feat_scratch.free_sync(api);
            freed += self.out_feats.free_sync(api);
            freed += self.mix_out.free_sync(api);
            freed += self.mix_ep.free_sync(api);
            freed += self.mix_raw_pk.free_sync(api);
            freed += self.mix_specs.free_sync(api);
            freed += self.loss_jobs.free_sync(api);
            freed += self.ref_ptrs.free_sync(api);
            freed += self.out_losses.free_sync(api);
            freed += self.out_weights.free_sync(api);
            freed += self.out_fine_am.free_sync(api);
            freed += self.shared_specs.free_sync(api);
            freed += self.stft_specs.free_sync(api);
            freed += self.analytic_jobs.free_sync(api);
            freed += self.drum_jobs.free_sync(api);
            freed
        }
    }

    pub(in crate::cuda_backend) struct RefSlotEntry {
        pub(in crate::cuda_backend) hash: u64,
        pub(in crate::cuda_backend) buf: Arc<OwnedGpuBuf>,
        pub(in crate::cuda_backend) len: usize,
        pub(in crate::cuda_backend) last_used_seq: u64,
        pub(in crate::cuda_backend) feats: Arc<Vec<AudioFeatures>>,
    }

    pub(in crate::cuda_backend) struct DrumRefSlotEntry {
        pub(in crate::cuda_backend) hash: u64,
        pub(in crate::cuda_backend) refs_bytes: Vec<u8>,
        pub(in crate::cuda_backend) refs_buf: Arc<OwnedGpuBuf>,
        pub(in crate::cuda_backend) masks_buf: Arc<OwnedGpuBuf>,
        pub(in crate::cuda_backend) len: usize,
        pub(in crate::cuda_backend) sr: u32,
        pub(in crate::cuda_backend) n_samples: usize,
        pub(in crate::cuda_backend) last_used_seq: u64,
        pub(in crate::cuda_backend) flat_b: Vec<f32>,
    }

    pub(in crate::cuda_backend) struct CudaStreamSlot {
        pub(in crate::cuda_backend) stream: CUstream,
        pub(in crate::cuda_backend) dev_scratch: DeviceScratch,
        pub(in crate::cuda_backend) host_scratch: HostScratch,
        pub(in crate::cuda_backend) last_used: std::time::Instant,
    }

    unsafe impl Send for CudaStreamSlot {}

    pub(in crate::cuda_backend) struct MaskCache {
        pub(in crate::cuda_backend) mask_map: std::collections::HashMap<(u32, i32), usize>,
        pub(in crate::cuda_backend) h_masks: Vec<FeatureMasksGpu>,
        pub(in crate::cuda_backend) d_masks: Option<Arc<OwnedGpuBuf>>,
        pub(in crate::cuda_backend) d_masks_uploaded_len: usize,
    }

    impl MaskCache {
        pub(in crate::cuda_backend) fn new() -> Self {
            Self {
                mask_map: std::collections::HashMap::new(),
                h_masks: Vec::new(),
                d_masks: None,
                d_masks_uploaded_len: 0,
            }
        }

        pub(in crate::cuda_backend) fn ensure_mask_index(&mut self, sr: u32, midi_pitch: i32) -> Result<usize, String> {
            let key = (sr, midi_pitch);
            if let Some(&idx) = self.mask_map.get(&key) {
                return Ok(idx);
            }
            let boxed = build_feature_masks_gpu(sr, midi_pitch)?;
            let idx = self.h_masks.len();
            self.h_masks.push(*boxed);
            self.mask_map.insert(key, idx);
            Ok(idx)
        }

        /// Returns an `Arc<OwnedGpuBuf>` that callers hold alive across kernel launch + stream sync.
        /// Replaced mask buffers are freed automatically once all in-flight streams finish reading them.
        pub(in crate::cuda_backend) fn upload_if_needed(
            &mut self,
            alloc: &Arc<GpuAllocator>,
            api: &CudaDriverApi,
            ctx: CUcontext,
            on_oom: Option<&dyn Fn()>,
        ) -> Result<Arc<OwnedGpuBuf>, String> {
            let elem_size = std::mem::size_of::<FeatureMasksGpu>();
            let len = self.h_masks.len();
            if len == 0 {
                if let Some(ref existing) = self.d_masks {
                    return Ok(Arc::clone(existing));
                }
                let buf = Arc::new(alloc.alloc_owned(elem_size, on_oom)?);
                self.d_masks = Some(Arc::clone(&buf));
                return Ok(buf);
            }
            let needed_bytes = len * elem_size;
            let need_realloc = match self.d_masks {
                None => true,
                Some(ref b) => b.cap_bytes < needed_bytes,
            };
            if need_realloc {
                let cap_elems = len.next_power_of_two().max(128);
                let new_buf = Arc::new(alloc.alloc_owned(cap_elems * elem_size, on_oom)?);
                self.d_masks = Some(Arc::clone(&new_buf));
                self.d_masks_uploaded_len = 0;
            }
            let buf = Arc::clone(self.d_masks.as_ref().unwrap());
            if self.d_masks_uploaded_len < len {
                let start = self.d_masks_uploaded_len;
                let delta_bytes = (len - start) * elem_size;
                let dev_dst = buf.ptr + (start * elem_size) as u64;
                unsafe {
                    api.check("cuCtxSetCurrent(masks)", (api.cu_ctx_set_current)(ctx))?;
                    api.check(
                        "cuMemcpyHtoD_v2(masks)",
                        (api.cu_memcpy_htod)(
                            dev_dst,
                            self.h_masks[start..].as_ptr() as *const c_void,
                            delta_bytes,
                        ),
                    )?;
                    // Non-blocking worker streams do not sync with default stream 0; ensure DMA
                    // has landed in VRAM before any worker stream launches a kernel reading d_masks.
                    if let Some(sync_fn) = api.cu_stream_synchronize {
                        api.check("cuStreamSynchronize(masks)", sync_fn(std::ptr::null_mut()))?;
                    } else {
                        api.check("cuCtxSynchronize(masks)", (api.cu_ctx_synchronize)())?;
                    }
                }
                self.d_masks_uploaded_len = len;
            }
            Ok(buf)
        }

        pub(in crate::cuda_backend) fn clear(&mut self) {
            self.d_masks = None;
            self.d_masks_uploaded_len = 0;
        }
    }

    pub(in crate::cuda_backend) struct RefCaches {
        pub(in crate::cuda_backend) ref_slots: Vec<RefSlotEntry>,
        pub(in crate::cuda_backend) drum_ref_slots: Vec<DrumRefSlotEntry>,
        pub(in crate::cuda_backend) access_seq: u64,
    }

    impl RefCaches {
        pub(in crate::cuda_backend) fn new() -> Self {
            Self {
                ref_slots: Vec::new(),
                drum_ref_slots: Vec::new(),
                access_seq: 0,
            }
        }

        #[inline]
        pub(in crate::cuda_backend) fn next_seq(&mut self) -> u64 {
            self.access_seq = self.access_seq.wrapping_add(1);
            self.access_seq
        }

        /// Evicts unreferenced (`Arc::strong_count == 1`) LRU entries down to `keep_melodic` / `keep_drum`.
        /// Never evicts a live handle, and immediately frees evicted VRAM via `OwnedGpuBuf::drop`.
        pub(in crate::cuda_backend) fn evict_unreferenced_lru(
            &mut self,
            keep_melodic: usize,
            keep_drum: usize,
        ) {
            if self.ref_slots.len() > keep_melodic {
                let mut excess = self.ref_slots.len() - keep_melodic;
                let mut cands: Vec<(usize, u64)> = self
                    .ref_slots
                    .iter()
                    .enumerate()
                    .filter(|(_, s)| Arc::strong_count(&s.buf) == 1)
                    .map(|(i, s)| (i, s.last_used_seq))
                    .collect();
                cands.sort_unstable_by_key(|&(_, seq)| seq);
                let mut remove_idx: Vec<usize> = cands
                    .into_iter()
                    .take(excess)
                    .map(|(i, _)| i)
                    .collect();
                remove_idx.sort_unstable_by(|a, b| b.cmp(a));
                for idx in remove_idx {
                    self.ref_slots.swap_remove(idx);
                    excess = excess.saturating_sub(1);
                }
                let _ = excess;
            }
            if self.drum_ref_slots.len() > keep_drum {
                let excess = self.drum_ref_slots.len() - keep_drum;
                let mut cands: Vec<(usize, u64)> = self
                    .drum_ref_slots
                    .iter()
                    .enumerate()
                    .filter(|(_, s)| {
                        Arc::strong_count(&s.refs_buf) == 1 && Arc::strong_count(&s.masks_buf) == 1
                    })
                    .map(|(i, s)| (i, s.last_used_seq))
                    .collect();
                cands.sort_unstable_by_key(|&(_, seq)| seq);
                let mut remove_idx: Vec<usize> = cands
                    .into_iter()
                    .take(excess)
                    .map(|(i, _)| i)
                    .collect();
                remove_idx.sort_unstable_by(|a, b| b.cmp(a));
                for idx in remove_idx {
                    self.drum_ref_slots.swap_remove(idx);
                }
            }
        }

        pub(in crate::cuda_backend) fn clear(&mut self) {
            self.ref_slots.clear();
            self.drum_ref_slots.clear();
        }
    }
}

#[cfg(windows)]
pub(super) use win_types::*;
