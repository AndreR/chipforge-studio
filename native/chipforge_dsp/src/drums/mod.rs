use crate::autotune::{
    report_subprogress, should_use_rayon, NoteSample, SUBSTAGE_COARSE_SWEEP, SUBSTAGE_CROSS_2V,
    SUBSTAGE_FILTER_GRID, SUBSTAGE_LOCAL_POLISH,
};
use crate::shared_opt::{
    active_filter_opt, hz_to_gt2_cutoff_byte, hz_to_gt2_note_and_cents, layer_vol_to_gain,
    mix_fixed_and_layer_vol, sanitize_filter_spec as sanitize_drum_filter,
};
use crate::sid_model::{
    compute_physical_gatetimers, genome_uses_pulse, sanitize_pulsetable,
    FastGt2SidRenderer, FilterSpec, SidGenome, ERB_BAND_EDGES,
};
use rand::rngs::SmallRng;
use rand::{RngExt, SeedableRng};
use rayon::prelude::*;
use realfft::num_complex::Complex;
use realfft::{RealFftPlanner, RealToComplex};
use std::cell::RefCell;
use std::collections::{HashMap, HashSet, VecDeque};
use std::f32::consts::PI;
use std::sync::Arc;


mod features;
mod multi_layer;
mod optimize_1v;
mod seeds;

#[cfg(test)]
mod tests;

pub use features::{
    compute_drum_audio_features, compute_drum_diff_compass, compute_drum_patch_loss,
};
pub(crate) use features::compute_drum_tonal_noise_pen;
use features::{
    drum_dual_gate_identical, eval_drum_cands, eval_drum_dual_gate, log48_bin_bounds, DRUM_TLS,
};

pub use seeds::{build_drum_candidate_genomes, sanitize_drum_genome};
use seeds::{
    analyze_drum_reference_seeds, build_drum_candidate_genomes_no_mod, build_drum_filter_grid,
    drum_base_key, make_drum_genome, mutate_drum_wt_structural, screen_filter_grid_for_bases,
    strip_drum_mod_bits, DrumBaseKey,
};

pub use optimize_1v::optimize_drum_patch_ex;
use optimize_1v::optimize_drum_patch_core;

pub use multi_layer::{
    eval_drum_cross_sid_loss, optimize_drum_all_tiers_ex, optimize_drum_cross_sid_2v,
    optimize_drum_cross_sid_3v, optimize_drum_cross_sid_3v_ex, optimize_drum_same_chip_2v,
    optimize_drum_same_chip_3v, DrumAllTiersResult,
};
use multi_layer::render_drum_wav_for_gate;

pub(crate) const CHATTER_BAND_EDGES: [f64; 9] = [
    30.0, 150.0, 350.0, 750.0, 1500.0, 3000.0, 6000.0, 12000.0, 22000.0,
];
pub(crate) const HF5_BAND_EDGES: [f64; 6] = [400.0, 750.0, 1500.0, 3000.0, 6000.0, 12000.0];
pub(crate) const DRUM_MAX_HF5_FRAMES: usize = 320;
const DRUM_GATE_LONG_W: f32 = 0.88;
const DRUM_GATE_SHORT_W: f32 = 0.12;
pub(crate) const FINE_SPEC_BINS: usize = 48;
pub(crate) const FINE_F_MIN: f64 = 40.0;
pub(crate) const FINE_F_MAX: f64 = 12000.0;
#[cfg(windows)]
pub(crate) use features::{DrumBinTables, Log48Map};

#[derive(Clone, Debug)]
pub struct DrumAudioFeatures {
    pub peak: f32,
    pub erb_trans: [f32; 24],
    pub erb_body: [f32; 24],
    pub erb_tail: [f32; 24],
    pub fine_spec_db: [f32; 48],
    pub env_curve: [f32; 20],
    pub far_tail_curve: Option<[f32; 6]>,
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
    pub hf5_chatter: f32,
    pub short_flat_p20: f32,
    pub fine_mod_ring: f32,
    pub f0_curve: [f32; 8],
    pub centroid_curve: [f32; 8],
}

#[derive(Clone, Debug)]
pub struct BlueIsland {
    pub f_hz: f32,
    pub t_start_frac: f32,
    pub t_end_frac: f32,
    pub deficit_db: f32,
}

#[derive(Clone, Debug)]
pub struct DiffSpecCompass {
    pub pitch_shift_st: f32,
    pub pitch_slope_err_st: f32,
    pub hf_bias_db: f32,
    pub lf_bias_db: f32,
    pub early_bias_db: f32,
    pub tail_bias_db: f32,
    pub blue_island: BlueIsland,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct Drum2SidResult {
    pub g1: SidGenome,
    pub f1: FilterSpec,
    pub loss_1v: f32,
    pub has_2sid: u8,
    pub vol2: u8,
    pub _pad0: u16,
    pub g2: SidGenome,
    pub f2: FilterSpec,
    pub loss_2sid: f32,
    pub detune2_cents: f32,
}

const _: () = assert!(std::mem::size_of::<Drum2SidResult>() == 336);

#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct Drum3SidResult {
    pub g1: SidGenome,
    pub f1: FilterSpec,
    pub g2: SidGenome,
    pub f2: FilterSpec,
    pub g3: SidGenome,
    pub f3: FilterSpec,
    pub detune1_cents: f32,
    pub detune2_cents: f32,
    pub detune3_cents: f32,
    pub loss_2sid: f32,
    pub loss_3sid: f32,
    pub vol1: u8,
    pub vol2: u8,
    pub vol3: u8,
    pub has_3sid: u8,
}
