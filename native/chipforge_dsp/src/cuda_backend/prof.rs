use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::OnceLock;

static CUDA_PROF_ENABLED: OnceLock<bool> = OnceLock::new();
pub(super) static PROF_SYNTH_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_SYNTH_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_FEAT_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_FEAT_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_LOSS_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_LOSS_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_STFT_MIX_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_STFT_MIX_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_ANALYTIC_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_ANALYTIC_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_DRUM_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_DRUM_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_HOST_PACK_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_HOST_PACK_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_MIX_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_MIX_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_STFT_BANK_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_STFT_BANK_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_SLOT_WAIT_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_SLOT_WAIT_CALLS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_SLOT_HELD_US: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_MAX_CONC_SLOTS: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_CONC_SUM: AtomicU64 = AtomicU64::new(0);
pub(super) static PROF_CONC_SAMPLES: AtomicU64 = AtomicU64::new(0);

#[inline]
pub(super) fn print_cuda_prof_line() {
    let cs = PROF_CONC_SAMPLES.load(Ordering::Relaxed);
    let avg_conc = if cs > 0 {
        PROF_CONC_SUM.load(Ordering::Relaxed) as f64 / cs as f64
    } else {
        0.0
    };
    eprintln!(
        "[CUDA_PROF] synth({}):{:.1}ms feat({}):{:.1}ms loss({}):{:.1}ms stft_mix({}):{:.1}ms analytic({}):{:.1}ms drum({}):{:.1}ms | pack({}):{:.1}ms mix({}):{:.1}ms stft_bank({}):{:.1}ms slot_wait({}):{:.1}ms slot_held:{:.1}ms conc(avg={:.2},max={})",
        PROF_SYNTH_CALLS.load(Ordering::Relaxed),
        PROF_SYNTH_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_FEAT_CALLS.load(Ordering::Relaxed),
        PROF_FEAT_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_LOSS_CALLS.load(Ordering::Relaxed),
        PROF_LOSS_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_STFT_MIX_CALLS.load(Ordering::Relaxed),
        PROF_STFT_MIX_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_ANALYTIC_CALLS.load(Ordering::Relaxed),
        PROF_ANALYTIC_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_DRUM_CALLS.load(Ordering::Relaxed),
        PROF_DRUM_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_HOST_PACK_CALLS.load(Ordering::Relaxed),
        PROF_HOST_PACK_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_MIX_CALLS.load(Ordering::Relaxed),
        PROF_MIX_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_STFT_BANK_CALLS.load(Ordering::Relaxed),
        PROF_STFT_BANK_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_SLOT_WAIT_CALLS.load(Ordering::Relaxed),
        PROF_SLOT_WAIT_US.load(Ordering::Relaxed) as f64 / 1e3,
        PROF_SLOT_HELD_US.load(Ordering::Relaxed) as f64 / 1e3,
        avg_conc,
        PROF_MAX_CONC_SLOTS.load(Ordering::Relaxed),
    );
}

#[inline]
pub(super) fn cuda_prof_enabled() -> bool {
    *CUDA_PROF_ENABLED.get_or_init(|| {
        std::env::var("CHIPFORGE_CUDA_PROF")
            .ok()
            .is_some_and(|v| v == "1" || v.eq_ignore_ascii_case("true"))
    })
}
