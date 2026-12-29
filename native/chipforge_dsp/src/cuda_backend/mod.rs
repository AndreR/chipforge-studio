//! Zero-dependency dynamic CUDA Driver API backend for cycle-exact reSID-fp synthesis.
//!
//! Dynamically loads `nvcuda.dll` at runtime on Windows (`LoadLibraryA` / `GetProcAddress`)
//! with zero external crate dependencies and clean CPU fallback (`try_init() -> None`) on
//! non-Windows targets, systems without an NVIDIA driver, or GPUs older than SM 7.0.

use crate::drums::DrumAudioFeatures;
use crate::loss::{
    analytic_mix_vib_penalty, compute_genome_pitch_penalty,
    compute_sustained_decay_extrapolation_penalty, AudioFeatures,
};
pub use crate::loss::{
    RESID_PATCH_FLAG_FAST_F1, RESID_PATCH_FLAG_IS_REF, RESID_PATCH_FLAG_PITCH_STATIC,
    RESID_PATCH_FLAG_SKIP_TICK_FLUX,
};
#[cfg(windows)]
use crate::resid_fp::chip_tables;
use crate::resid_fp::ChipTables;
use crate::sid_model::{SidGenome, PAL_FPS};
use std::sync::atomic::{AtomicUsize, Ordering as AtomicOrdering};
use std::sync::LazyLock;

pub const RESID_FLAG_VOICE_FILTERED: u8 = 0x01;
pub const RESID_FLAG_IS_6581: u8 = 0x02;
pub const RESID_FLAG_TRIM_TEST_F0: u8 = 0x04;
pub const RESID_FLAG_PEAK_NORM: u8 = 0x08;

pub const RESID_FEAT_MAX_FRAMES: usize = 256;
pub const RESID_FEAT_MAX_WIN_LEN: usize = 2048;
pub const RESID_FEAT_MAX_BINS: usize = 1025;
pub const RESID_FEAT_MAX_M_MAIN: usize = 2048;
pub const RESID_FEAT_MAX_S_WIN: usize = 1536;
pub const RESID_FEAT_MAX_M_SHORT: usize = 2048;
pub const RESID_FEAT_MAX_V_WIN: usize = 3072;
pub const RESID_FEAT_MAX_EFRAMES: usize = 192;
pub const RESID_FEAT_MAX_SFRAMES: usize = 96;
pub const RESID_FEAT_MAX_ATT_SLICE: usize = 64;
pub const RESID_FEAT_SCRATCH_FLOATS: usize = 16384;
pub const RESID_DRUM_MAX_CHAT_FRAMES: usize = 128;
pub const RESID_DRUM_MAX_HF5_FRAMES: usize = crate::drums::DRUM_MAX_HF5_FRAMES;


pub(crate) fn parse_cuda_batch_threshold(raw: Option<&str>) -> usize {
    raw.and_then(|v| v.trim().parse::<usize>().ok())
        .filter(|&v| v >= 1)
        .unwrap_or(384)
}

pub fn cuda_batch_threshold() -> usize {
    static THRESHOLD: LazyLock<usize> = LazyLock::new(|| {
        parse_cuda_batch_threshold(std::env::var("CHIPFORGE_CUDA_THRESHOLD").ok().as_deref())
    });
    *THRESHOLD
}


#[inline]
pub fn default_samples_per_frame(sample_rate: u32) -> usize {
    let sr = sample_rate.max(8000);
    ((sr as f64 / PAL_FPS).round() as usize).max(16)
}


static GLOBAL_CUDA_ENGINE: LazyLock<Option<CudaResidEngine>> =
    LazyLock::new(CudaResidEngine::try_init);

/// Global singleton CUDA reSID-fp engine, initialized lazily on first access.
/// Returns `None` if CUDA is unavailable, disabled (`CHIPFORGE_DISABLE_CUDA=1`),
/// `resid_fp_batch.ptx` cannot be found, or no SM >= 7.0 GPU is present.
pub fn global_cuda_engine() -> Option<&'static CudaResidEngine> {
    GLOBAL_CUDA_ENGINE.as_ref()
}


#[cfg(windows)]
mod driver;
#[cfg(windows)]
use driver::*;

mod types;
pub use types::*;

#[cfg(windows)]
mod prof;
#[cfg(windows)]
use prof::*;

#[cfg(windows)]
mod slot_ops;

#[cfg(windows)]
mod engine;
#[cfg(windows)]
pub use engine::CudaResidEngine;

#[cfg(windows)]
mod melodic_ops;

#[cfg(windows)]
mod mix_stft_ops;

#[cfg(windows)]
mod drum_ops;

#[cfg(not(windows))]
mod stub;
#[cfg(not(windows))]
pub use stub::CudaResidEngine;

mod microbatch;
pub use microbatch::{
    active_workers_hint, cuda_microbatch_enabled, cuda_microbatch_min_jobs, gpu_batch_wait_ms,
    gpu_target_batch, set_active_workers_hint, ACTIVE_WORKERS_HINT,
};

#[cfg(test)]
mod tests;

#[cfg(test)]
static GPU_EXCLUSIVE_TEST_LOCK: std::sync::RwLock<()> = std::sync::RwLock::new(());

#[cfg(test)]
pub(crate) fn gpu_test_read_lock() -> std::sync::RwLockReadGuard<'static, ()> {
    GPU_EXCLUSIVE_TEST_LOCK
        .read()
        .unwrap_or_else(|e| e.into_inner())
}

#[cfg(test)]
pub(crate) fn gpu_test_write_lock() -> std::sync::RwLockWriteGuard<'static, ()> {
    GPU_EXCLUSIVE_TEST_LOCK
        .write()
        .unwrap_or_else(|e| e.into_inner())
}

#[cfg(test)]
pub(crate) struct CudaTestLease {
    pub(crate) eng: &'static CudaResidEngine,
    _guard: std::sync::RwLockReadGuard<'static, ()>,
}

#[cfg(test)]
impl std::ops::Deref for CudaTestLease {
    type Target = CudaResidEngine;
    fn deref(&self) -> &Self::Target {
        self.eng
    }
}

#[cfg(test)]
pub(crate) struct CudaExclusiveTestLease {
    pub(crate) eng: &'static CudaResidEngine,
    _guard: std::sync::RwLockWriteGuard<'static, ()>,
}

#[cfg(test)]
impl std::ops::Deref for CudaExclusiveTestLease {
    type Target = CudaResidEngine;
    fn deref(&self) -> &Self::Target {
        self.eng
    }
}

/// Test-only GPU gate: returns a shared-lock lease to the engine, or logs a loud SKIPPED line.
/// Set CHIPFORGE_REQUIRE_GPU=1 to make a missing GPU a hard failure.
#[cfg(test)]
pub(crate) fn require_cuda_engine_or_skip(test_name: &str) -> Option<CudaTestLease> {
    match global_cuda_engine() {
        Some(eng) => Some(CudaTestLease {
            eng,
            _guard: gpu_test_read_lock(),
        }),
        None => {
            if std::env::var("CHIPFORGE_REQUIRE_GPU").ok().as_deref() == Some("1") {
                panic!("{test_name}: CHIPFORGE_REQUIRE_GPU=1 is set, but no CUDA GPU is available");
            }
            eprintln!("SKIPPED ({test_name}): no CUDA GPU available (set CHIPFORGE_REQUIRE_GPU=1 to fail instead)");
            None
        }
    }
}

/// Test-only exclusive GPU gate for tests that inspect or mutate process-wide CUDA cache/microbatch state.
#[cfg(test)]
pub(crate) fn require_cuda_engine_exclusive_or_skip(
    test_name: &str,
) -> Option<CudaExclusiveTestLease> {
    match global_cuda_engine() {
        Some(eng) => Some(CudaExclusiveTestLease {
            eng,
            _guard: gpu_test_write_lock(),
        }),
        None => {
            if std::env::var("CHIPFORGE_REQUIRE_GPU").ok().as_deref() == Some("1") {
                panic!("{test_name}: CHIPFORGE_REQUIRE_GPU=1 is set, but no CUDA GPU is available");
            }
            eprintln!("SKIPPED ({test_name}): no CUDA GPU available (set CHIPFORGE_REQUIRE_GPU=1 to fail instead)");
            None
        }
    }
}
