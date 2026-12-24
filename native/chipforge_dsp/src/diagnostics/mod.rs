pub mod ab_compare;
pub mod capture;
pub mod detectors;
pub mod events;
pub mod ffi;
pub mod lufs;
pub mod masking;
pub mod probe;
pub mod psycho;
pub mod quality_profile;

pub use ab_compare::analyze_ab_diagnostics;
pub use capture::{
    capture_ab_bundle, capture_sng_bundle, DiagCaptureBundle, DiagCaptureConfig, DiagRefBundle,
    DiagSidBundle, DiagTickSnapshot,
};
pub use detectors::{analyze_sng_diagnostics, analyze_wav_diagnostics};
pub use events::{
    FaultDomain, FactorCode, NativeAbMetrics, NativeDefectSpan, NativeWavHygieneReport, Severity,
    VITALITY_FLAG_BRIGHTNESS_COLLAPSED, VITALITY_FLAG_DUTY_THINNED,
    VITALITY_FLAG_TRANSIENT_CREST_CHOPPED, VITALITY_FLAG_TRANSIENT_CREST_LOST,
};
pub use ffi::{
    chipforge_diag_analyze_ab, chipforge_diag_analyze_sng, chipforge_diag_analyze_wav,
    chipforge_diag_capture_ab, chipforge_diag_capture_sng, chipforge_diag_downsample_24k_kaiser127,
    chipforge_diag_render_ab_wavs, chipforge_diag_render_reg_frames_stats,
    chipforge_diag_slice_probe_sng, chipforge_diag_slice_probe_wav, NativeDiagCaptureConfig,
    NativeDiagCaptureReport, NativeTickAttribution, DIAG_ATTR_FLAG_COMBO_DRUM,
    DIAG_ATTR_FLAG_INLINE_ARP, DIAG_ATTR_FLAG_PER_NOTE_FILTER,
};
pub use probe::{
    downsample_48k_to_24k_kaiser127, resample_to_24k_anti_aliased, NativeTimeSliceFrame,
    LINEAR_HARMONIC_BINS,
};
pub use quality_profile::{chipforge_eval_quality_profile, eval_quality_profile, NativeQualityProfile};
pub use lufs::{
    compute_active_span, compute_integrated_lufs_stereo, compute_signal_hygiene,
    compute_true_peak_dbtp_stereo, normalize_bundle_to_lufs, SignalHygiene,
};
