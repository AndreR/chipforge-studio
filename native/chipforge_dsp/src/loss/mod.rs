use crate::sid_model::{
    SidGenome, ERB_BAND_EDGES, PAL_FPS, RAW_ERB_EAR_WEIGHTS, RAW_SHORT_BAND_WEIGHTS,
    SHORT_BAND_EDGES, SID_ATT_MS_TBL, midi_pitch_to_hz,
};
use once_cell::sync::Lazy;
use realfft::num_complex::Complex;
use realfft::{RealFftPlanner, RealToComplex};
use std::cell::RefCell;
use std::collections::HashMap;
use std::f32::consts::PI;
use std::sync::{Arc, Mutex};

pub const RESID_PATCH_FLAG_IS_REF: u32 = 0x01;
pub const RESID_PATCH_FLAG_PITCH_STATIC: u32 = 0x02;
pub const RESID_PATCH_FLAG_SKIP_TICK_FLUX: u32 = 0x04;
pub const RESID_PATCH_FLAG_FAST_F1: u32 = 0x08;

pub(super) static EARLY_PITCH_RATIO_LUT: Lazy<[f64; 73]> = Lazy::new(|| {
    std::array::from_fn(|idx| {
        let q = -24 + idx as i32;
        2.0f64.powf((q as f64) * 0.5 / 12.0)
    })
});


#[derive(Clone, Debug, PartialEq)]
pub struct AudioFeatures {
    pub rms: Vec<f32>,
    pub rms_db: Vec<f32>,
    pub raw_rms: f32,
    pub raw_peak: f32,
    pub env_peak: f32,
    pub rise_frame: usize,
    pub onset_rms_fine: Vec<f32>,
    pub onset_rise_ms: f32,
    pub onset_spec_fine: Vec<f32>,
    pub n_sframes: usize,
    pub onset_flux_seq: Vec<f32>,
    pub onset_post_flux_rms: f32,
    pub onset_post_flux_peak: f32,
    pub sust_early_rms: f32,
    pub sust_late_rms: f32,
    pub rel_rms: f32,
    pub rel_late_rms: f32,
    pub att_erb_seq: Vec<f32>,
    pub att_slice_len: usize,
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
    pub spec_roughness: f32,
    pub amp_roughness: f32,
    pub am_mod_fast: f32,
    pub am_mod_slow: f32,
    pub fine_am_ring: f32,
    pub fine_am_rms_lo: f32,
    pub fine_am_rms_mid: f32,
    pub fine_am_rms_hi: f32,
    pub fine_am_pk_lo: f32,
    pub fine_am_pk_mid: f32,
    pub fine_am_pk_hi: f32,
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
    pub early_decay_curve: [f32; 15],
    pub early_decay_len: usize,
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
    pub max_dc_offset: f32,
    pub max_interior_erb_notch: f32,
    pub max_interior_rms_dropout: f32,
    pub chroma_vec: [f32; 12],
    pub sust_fine_spec: [f32; 48],
    pub tonal_pitch_st: f32,
    pub tonal_strength: f32,
    pub early_pitch_dev_st: f32,
    pub gate_frames: usize,
    pub n_frames: usize,
}


mod features;
mod masks;
mod patch_loss;

pub use features::{
    compute_audio_features, compute_audio_features_with_flags, compute_audio_features_with_peak,
};
pub use masks::{ErbConsts, FeatureMasks, ERB_CONSTS};
pub(crate) use masks::get_feature_masks;
use masks::{get_tls_hanning, get_tls_real_fft, percentile_active};
pub(crate) use patch_loss::resolve_effective_sustained_adsr;
pub use patch_loss::{
    analytic_mix_vib_penalty, compute_extra_layers_pitch_penalty, compute_genome_pitch_penalty,
    compute_patch_loss, compute_patch_loss_ms, compute_sustained_decay_extrapolation_penalty,
    eval_fine_am_ring_penalty,
};
