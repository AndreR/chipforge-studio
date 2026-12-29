pub mod audio_player;
pub mod autotune;
pub mod cuda_backend;
pub mod diagnostics;
pub mod drums;
pub mod ffi;
pub mod live_synth;
pub mod loss;
pub mod nn_seed;
pub use chipforge_sid_core::resid_fp;
pub mod sf2_synth;
pub mod shared_opt;
pub mod sid_model;

pub use audio_player::{
    NativeTrackerPreviewInst, NativeTrackerPreviewRow, NativeTrackerPreviewSong,
};
pub use ffi::*;
pub use live_synth::SidSynthPatch;
pub use sid_model::{
    render_sidfont_sequence_stereo, FastGt2SidRenderer, FilterSpec, SequenceLayerSpec, SidGenome,
    SidSequenceNote, SidSequenceTier,
};

pub(crate) use ffi::{ffi_guard, slice_from_raw_checked, slice_from_raw_mut_checked};

#[cfg(test)]
mod ffi_tests;
