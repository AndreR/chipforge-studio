pub mod capture;
pub mod ffi;
pub mod lufs;

pub use capture::{
    capture_ab_bundle, capture_sng_bundle, DiagCaptureBundle, DiagCaptureConfig, DiagRefBundle,
    DiagSidBundle, DiagTickSnapshot,
};
pub use ffi::{
    chipforge_diag_capture_ab, chipforge_diag_capture_sng, NativeDiagCaptureConfig,
    NativeDiagCaptureReport, NativeTickAttribution, DIAG_ATTR_FLAG_COMBO_DRUM,
    DIAG_ATTR_FLAG_INLINE_ARP, DIAG_ATTR_FLAG_PER_NOTE_FILTER,
};
pub use lufs::{
    compute_active_span, compute_integrated_lufs_stereo, compute_signal_hygiene,
    compute_true_peak_dbtp_stereo, normalize_bundle_to_lufs, SignalHygiene,
};
