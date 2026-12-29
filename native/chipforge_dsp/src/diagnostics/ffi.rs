use crate::audio_player::{
    MidiPreviewCtrl, MidiPreviewNote, NativeTrackerPreviewSong, TrackerSongSlices,
};
use crate::diagnostics::ab_compare::analyze_ab_diagnostics;
use crate::diagnostics::capture::{capture_ab_bundle, capture_sng_bundle, DiagCaptureConfig};
use crate::diagnostics::detectors::{analyze_sng_diagnostics, analyze_wav_diagnostics};
use crate::diagnostics::events::{NativeAbMetrics, NativeDefectSpan, NativeWavHygieneReport};
use crate::diagnostics::probe::{
    build_wav_slice_probe, compute_reg_frames_calibration_stats, resample_to_24k_anti_aliased,
    run_sng_or_ab_slice_probe, NativeTimeSliceFrame, SliceProbeWindow,
};
use crate::diagnostics::quality_profile::{eval_quality_profile, NativeQualityProfile};
use crate::{ffi_guard, slice_from_raw_checked, slice_from_raw_mut_checked};
use std::ffi::CStr;
use std::fs::File;
use std::io::Write;
use std::os::raw::c_char;
use std::panic::AssertUnwindSafe;

pub const DIAG_ATTR_FLAG_COMBO_DRUM: u16 = 1 << 0;
pub const DIAG_ATTR_FLAG_INLINE_ARP: u16 = 1 << 1;
pub const DIAG_ATTR_FLAG_PER_NOTE_FILTER: u16 = 1 << 2;

/// Blittable per-cell attribution (`20` bytes, align `4`).
/// Passed as a channel-major array of length `num_voices * total_rows`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct NativeTickAttribution {
    pub row_index: i32,
    pub bar: i16,
    pub beat_x100: i16,
    pub pattern_index: i16,
    pub midi_channel: i8,
    pub midi_note: i8,
    pub preset_id: u16,
    pub tier_cell_id: u16,
    pub flags: u16,
    pub combo_drum_ticks: u8,
    pub accompaniment_style_id: u8,
}

/// Blittable diagnostic capture configuration (`28` bytes, align `4`).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeDiagCaptureConfig {
    pub sample_rate: u32,
    pub stereo_mode: u8,
    pub normalize_lufs: u8,
    pub _pad0: u16,
    pub target_lufs: f32,
    pub preroll_ms: u32,
    pub lfsr_seed: u32,
    pub loop_row: i32,
    pub loop_wrap_ms: u32,
}

impl From<&NativeDiagCaptureConfig> for DiagCaptureConfig {
    fn from(c: &NativeDiagCaptureConfig) -> Self {
        Self {
            sample_rate: if c.sample_rate == 0 {
                crate::diagnostics::capture::DEFAULT_DIAG_SAMPLE_RATE
            } else {
                c.sample_rate
            },
            stereo_mode: c.stereo_mode,
            normalize_lufs: c.normalize_lufs != 0,
            target_lufs: if c.target_lufs.is_finite() {
                c.target_lufs
            } else {
                crate::diagnostics::capture::DEFAULT_DIAG_TARGET_LUFS
            },
            preroll_ms: c.preroll_ms,
            lfsr_seed: c.lfsr_seed,
            loop_row: c.loop_row,
            loop_wrap_ms: c.loop_wrap_ms,
        }
    }
}

/// Flat blittable diagnostic capture summary (`216` bytes, align `8`).
/// Contains zero pointers and zero strings; managed attribution strings live in `ChipForge.Core`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeDiagCaptureReport {
    pub sample_rate: u32,
    pub num_sids: u32,
    pub total_frames: u64,
    pub first_active_frame: u64,
    pub last_active_frame: u64,
    pub loop_seam_frame: i64,
    pub sid_lufs_raw: f32,
    pub sid_true_peak_dbtp: f32,
    pub sid_dc_offset: f32,
    pub sid_sub_rumble_db: f32,
    pub sid_clipped_samples: u32,
    pub active_ref_channel_mask: u16,
    pub stereo_mode: u8,
    pub _pad0: u8,
    pub chip_pan_l: [f32; 3],
    pub chip_pan_r: [f32; 3],
    pub chip_max_imd_residual: [f32; 3],
    pub chip_rms_imd_residual: [f32; 3],
    pub chip_max_quiescent_pop: [f32; 3],
    pub voice_pre_rms: [f32; 9],
    pub voice_post_rms: [f32; 9],
    pub loop_seam_max_step: f32,
    pub ref_lufs_raw: f32,
    pub ref_true_peak_dbtp: f32,
    pub tick_snapshot_count: u32,
    pub _pad1: u32,
}

fn fill_report_from_sid(
    dst: &mut NativeDiagCaptureReport,
    sid: &crate::diagnostics::capture::DiagSidBundle,
) {
    dst.sample_rate = sid.sample_rate;
    dst.num_sids = sid.num_sids as u32;
    dst.total_frames = sid.total_frames as u64;
    dst.first_active_frame = sid.raw_hygiene.first_active_frame as u64;
    dst.last_active_frame = sid.raw_hygiene.last_active_frame as u64;
    dst.loop_seam_frame = sid.loop_seam_frame.map(|f| f as i64).unwrap_or(-1);
    dst.sid_lufs_raw = sid.raw_hygiene.integrated_lufs;
    dst.sid_true_peak_dbtp = sid.raw_hygiene.true_peak_dbtp;
    dst.sid_dc_offset = sid.raw_hygiene.dc_offset;
    dst.sid_sub_rumble_db = sid.raw_hygiene.sub_rumble_db;
    dst.sid_clipped_samples = sid.raw_hygiene.clipped_samples;
    dst.stereo_mode = sid.stereo_mode;
    dst.chip_pan_l = [sid.chip_pan[0].0, sid.chip_pan[1].0, sid.chip_pan[2].0];
    dst.chip_pan_r = [sid.chip_pan[0].1, sid.chip_pan[1].1, sid.chip_pan[2].1];
    dst.chip_max_imd_residual = sid.chip_max_imd_residual;
    dst.chip_rms_imd_residual = sid.chip_rms_imd_residual;
    dst.chip_max_quiescent_pop = sid.chip_max_quiescent_pop;
    dst.voice_pre_rms = sid.voice_pre_rms;
    dst.voice_post_rms = sid.voice_post_rms;
    dst.loop_seam_max_step = sid.loop_seam_max_step;
    dst.tick_snapshot_count = sid.tick_snapshots.len() as u32;
    dst.ref_lufs_raw = -120.0;
    dst.ref_true_peak_dbtp = -120.0;
}

/// Captures a stateless multi-tap SID render and writes summary metrics to `out_report`.
/// Returns `0` on success, negative error codes on invalid arguments or render failure.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_capture_sng(
    song: *const NativeTrackerPreviewSong,
    config: *const NativeDiagCaptureConfig,
    attrs: *const NativeTickAttribution,
    attr_len: usize,
    out_report: *mut NativeDiagCaptureReport,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if song.is_null() || out_report.is_null() {
                return -1;
            }
            if !attrs.is_null() && attr_len > 0 && slice_from_raw_checked(attrs, attr_len).is_none()
            {
                return -2;
            }
            let cfg = if config.is_null() {
                DiagCaptureConfig::default()
            } else {
                DiagCaptureConfig::from(&*config)
            };
            let Some(slices) = TrackerSongSlices::from_ffi(&*song) else {
                return -3;
            };

            match capture_sng_bundle(&slices, &cfg) {
                Ok(sid) => {
                    let mut rep = NativeDiagCaptureReport::default();
                    fill_report_from_sid(&mut rep, &sid);
                    *out_report = rep;
                    0
                }
                Err(_) => -4,
            }
        }),
    )
}

/// Captures a lockstep multi-tap SID + dry `rustysynth` SF2 reference render and writes summary
/// metrics to `out_report`. Returns `0` on success, negative error codes on failure.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_capture_ab(
    song: *const NativeTrackerPreviewSong,
    config: *const NativeDiagCaptureConfig,
    attrs: *const NativeTickAttribution,
    attr_len: usize,
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    ctrls: *const MidiPreviewCtrl,
    num_ctrls: usize,
    out_report: *mut NativeDiagCaptureReport,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if song.is_null() || out_report.is_null() {
                return -1;
            }
            if !attrs.is_null() && attr_len > 0 && slice_from_raw_checked(attrs, attr_len).is_none()
            {
                return -2;
            }
            let cfg = if config.is_null() {
                DiagCaptureConfig::default()
            } else {
                DiagCaptureConfig::from(&*config)
            };
            let Some(slices) = TrackerSongSlices::from_ffi(&*song) else {
                return -3;
            };

            let sf2_str = if sf2_path.is_null() {
                ""
            } else {
                CStr::from_ptr(sf2_path).to_str().unwrap_or("")
            };
            let note_slice = if num_notes == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(notes, num_notes) {
                s
            } else {
                return -5;
            };
            let ctrl_slice = if num_ctrls == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(ctrls, num_ctrls) {
                s
            } else {
                return -6;
            };

            match capture_ab_bundle(&slices, &cfg, sf2_str, note_slice, ctrl_slice) {
                Ok(bundle) => {
                    let mut rep = NativeDiagCaptureReport::default();
                    fill_report_from_sid(&mut rep, &bundle.sid);
                    if let Some(ref r) = bundle.reference {
                        rep.active_ref_channel_mask = r.active_channel_mask;
                        rep.ref_lufs_raw = r.raw_hygiene.integrated_lufs;
                        rep.ref_true_peak_dbtp = r.raw_hygiene.true_peak_dbtp;
                    }
                    *out_report = rep;
                    0
                }
                Err(_) => -4,
            }
        }),
    )
}

/// Runs standalone WAV hygiene + orthogonal psychoacoustic defect detection.
/// Returns total number of detected spans (writes up to `max_spans` into `out_spans`), or `< 0` on error.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_analyze_wav(
    left: *const f32,
    right: *const f32,
    num_frames: usize,
    sample_rate: u32,
    out_hygiene: *mut NativeWavHygieneReport,
    out_spans: *mut NativeDefectSpan,
    max_spans: usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if out_hygiene.is_null() {
                return -1;
            }
            if num_frames == 0 {
                *out_hygiene = NativeWavHygieneReport {
                    sample_rate,
                    integrated_lufs: -120.0,
                    true_peak_dbtp: -120.0,
                    sub_rumble_db: -120.0,
                    ..Default::default()
                };
                return 0;
            }
            let Some(l_slice) = slice_from_raw_checked(left, num_frames) else {
                return -1;
            };
            let r_slice = if right.is_null() {
                l_slice
            } else if let Some(rs) = slice_from_raw_checked(right, num_frames) {
                rs
            } else {
                return -2;
            };

            let (hygiene, spans) = analyze_wav_diagnostics(l_slice, r_slice, sample_rate);
            *out_hygiene = hygiene;
            if max_spans > 0 && !out_spans.is_null() {
                if let Some(dst) = slice_from_raw_mut_checked(out_spans, max_spans) {
                    let copy_n = spans.len().min(dst.len());
                    dst[..copy_n].copy_from_slice(&spans[..copy_n]);
                }
            }
            spans.len() as i32
        }),
    )
}

/// Runs stateless multi-tap SID `.sng` capture + all orthogonal `.sng` detectors.
/// Returns total number of detected spans (writes up to `max_spans` into `out_spans`), or `< 0` on error.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_analyze_sng(
    song: *const NativeTrackerPreviewSong,
    config: *const NativeDiagCaptureConfig,
    attrs: *const NativeTickAttribution,
    attr_len: usize,
    out_report: *mut NativeDiagCaptureReport,
    out_spans: *mut NativeDefectSpan,
    max_spans: usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if song.is_null() || out_report.is_null() {
                return -1;
            }
            let attr_slice = if attrs.is_null() || attr_len == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(attrs, attr_len) {
                s
            } else {
                return -2;
            };
            let cfg = if config.is_null() {
                DiagCaptureConfig::default()
            } else {
                DiagCaptureConfig::from(&*config)
            };
            let Some(slices) = TrackerSongSlices::from_ffi(&*song) else {
                return -3;
            };

            match capture_sng_bundle(&slices, &cfg) {
                Ok(sid) => {
                    let mut rep = NativeDiagCaptureReport::default();
                    fill_report_from_sid(&mut rep, &sid);
                    *out_report = rep;
                    let spans = analyze_sng_diagnostics(&sid, attr_slice, slices.total_rows);
                    if max_spans > 0 && !out_spans.is_null() {
                        if let Some(dst) = slice_from_raw_mut_checked(out_spans, max_spans) {
                            let copy_n = spans.len().min(dst.len());
                            dst[..copy_n].copy_from_slice(&spans[..copy_n]);
                        }
                    }
                    spans.len() as i32
                }
                Err(_) => -4,
            }
        }),
    )
}

/// Writes interleaved 16-bit PCM stereo WAV cleanly without touching global audio state.
fn write_stereo_wav_16bit(path: &str, left: &[f32], right: &[f32], sr: u32) -> Result<(), String> {
    let frames = left.len().min(right.len());
    if frames == 0 {
        return Err("Empty PCM buffer".to_string());
    }
    let data_bytes = (frames * 2 * 2) as u32;
    let riff_size = 36u32.saturating_add(data_bytes);
    let byte_rate = sr * 4;
    let mut f = File::create(path).map_err(|e| format!("Failed to create WAV '{path}': {e}"))?;
    f.write_all(b"RIFF").map_err(|e| e.to_string())?;
    f.write_all(&riff_size.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(b"WAVEfmt ").map_err(|e| e.to_string())?;
    f.write_all(&16u32.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(&1u16.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(&2u16.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(&sr.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(&byte_rate.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(&4u16.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(&16u16.to_le_bytes()).map_err(|e| e.to_string())?;
    f.write_all(b"data").map_err(|e| e.to_string())?;
    f.write_all(&data_bytes.to_le_bytes()).map_err(|e| e.to_string())?;
    let mut raw = Vec::with_capacity(frames * 4);
    for i in 0..frames {
        let ql = (left[i].clamp(-1.0, 1.0) * 32767.0).round() as i16;
        let qr = (right[i].clamp(-1.0, 1.0) * 32767.0).round() as i16;
        raw.extend_from_slice(&ql.to_le_bytes());
        raw.extend_from_slice(&qr.to_le_bytes());
    }
    f.write_all(&raw).map_err(|e| e.to_string())?;
    Ok(())
}

/// Runs full lockstep Etappe-3 A/B analysis: multi-tap SID capture, dry parallel `rustysynth`
/// reference capture, stereo-aware simultaneous masking, 75 ms chroma / octave / envelope / timbre
/// checks, salience recall vs. `HARDWARE_POLYPHONY_CEILING`, `VitalityGuardrails`, and all
/// intrinsic `.sng` detectors.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_analyze_ab(
    song: *const NativeTrackerPreviewSong,
    config: *const NativeDiagCaptureConfig,
    attrs: *const NativeTickAttribution,
    attr_len: usize,
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    ctrls: *const MidiPreviewCtrl,
    num_ctrls: usize,
    out_report: *mut NativeDiagCaptureReport,
    out_ab: *mut NativeAbMetrics,
    out_spans: *mut NativeDefectSpan,
    max_spans: usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if song.is_null() || out_report.is_null() || out_ab.is_null() {
                return -1;
            }
            let attr_slice = if attrs.is_null() || attr_len == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(attrs, attr_len) {
                s
            } else {
                return -2;
            };
            let cfg = if config.is_null() {
                DiagCaptureConfig::default()
            } else {
                DiagCaptureConfig::from(&*config)
            };
            let Some(slices) = TrackerSongSlices::from_ffi(&*song) else {
                return -3;
            };
            let sf2_str = if sf2_path.is_null() {
                ""
            } else {
                CStr::from_ptr(sf2_path).to_str().unwrap_or("")
            };
            let note_slice = if num_notes == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(notes, num_notes) {
                s
            } else {
                return -5;
            };
            let ctrl_slice = if num_ctrls == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(ctrls, num_ctrls) {
                s
            } else {
                return -6;
            };

            match capture_ab_bundle(&slices, &cfg, sf2_str, note_slice, ctrl_slice) {
                Ok(bundle) => {
                    let mut rep = NativeDiagCaptureReport::default();
                    fill_report_from_sid(&mut rep, &bundle.sid);
                    let (ab_metrics, spans) = if let Some(ref r) = bundle.reference {
                        rep.active_ref_channel_mask = r.active_channel_mask;
                        rep.ref_lufs_raw = r.raw_hygiene.integrated_lufs;
                        rep.ref_true_peak_dbtp = r.raw_hygiene.true_peak_dbtp;
                        analyze_ab_diagnostics(
                            &bundle.sid,
                            r,
                            attr_slice,
                            slices.total_rows,
                            note_slice,
                        )
                    } else {
                        (
                            NativeAbMetrics::default(),
                            analyze_sng_diagnostics(&bundle.sid, attr_slice, slices.total_rows),
                        )
                    };
                    *out_report = rep;
                    *out_ab = ab_metrics;
                    if max_spans > 0 && !out_spans.is_null() {
                        if let Some(dst) = slice_from_raw_mut_checked(out_spans, max_spans) {
                            let copy_n = spans.len().min(dst.len());
                            dst[..copy_n].copy_from_slice(&spans[..copy_n]);
                        }
                    }
                    spans.len() as i32
                }
                Err(_) => -4,
            }
        }),
    )
}

/// Renders stateless dry 48 kHz WAV file(s) (`sid_wav_path` and optional `ref_wav_path`) without
/// mutating global `PLAYER` audio state. Returns `0` on success, `< 0` on error.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_render_ab_wavs(
    song: *const NativeTrackerPreviewSong,
    config: *const NativeDiagCaptureConfig,
    sid_wav_path: *const c_char,
    ref_wav_path: *const c_char,
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    ctrls: *const MidiPreviewCtrl,
    num_ctrls: usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if song.is_null() {
                return -1;
            }
            let cfg = if config.is_null() {
                DiagCaptureConfig::default()
            } else {
                DiagCaptureConfig::from(&*config)
            };
            let Some(slices) = TrackerSongSlices::from_ffi(&*song) else {
                return -3;
            };
            let sf2_str = if sf2_path.is_null() {
                ""
            } else {
                CStr::from_ptr(sf2_path).to_str().unwrap_or("")
            };
            let note_slice = if num_notes == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(notes, num_notes) {
                s
            } else {
                return -5;
            };
            let ctrl_slice = if num_ctrls == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(ctrls, num_ctrls) {
                s
            } else {
                return -6;
            };

            let Ok(bundle) = capture_ab_bundle(&slices, &cfg, sf2_str, note_slice, ctrl_slice)
            else {
                return -4;
            };

            if !sid_wav_path.is_null() {
                if let Ok(p) = CStr::from_ptr(sid_wav_path).to_str() {
                    if !p.trim().is_empty()
                        && write_stereo_wav_16bit(
                            p,
                            &bundle.sid.sid_master_l,
                            &bundle.sid.sid_master_r,
                            bundle.sid.sample_rate,
                        )
                        .is_err()
                    {
                        return -7;
                    }
                }
            }
            if !ref_wav_path.is_null() {
                if let (Ok(p), Some(ref r)) = (CStr::from_ptr(ref_wav_path).to_str(), bundle.reference) {
                    if !p.trim().is_empty()
                        && write_stereo_wav_16bit(
                            p,
                            &r.ref_master_l,
                            &r.ref_master_r,
                            r.sample_rate,
                        )
                        .is_err()
                    {
                        return -8;
                    }
                }
            }
            0
        }),
    )
}

/// Anti-aliased 127-tap Kaiser-Sinc FIR downsampler to `24_000 Hz` mono.
/// Returns total samples written/needed, or `< 0` on error.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_downsample_24k_kaiser127(
    src: *const f32,
    src_len: usize,
    src_sr: u32,
    dst: *mut f32,
    dst_cap: usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            let Some(s) = slice_from_raw_checked(src, src_len) else {
                return -1;
            };
            let res = resample_to_24k_anti_aliased(s, src_sr);
            if dst_cap > 0 && !dst.is_null() {
                if let Some(d) = slice_from_raw_mut_checked(dst, dst_cap) {
                    let n = res.len().min(d.len());
                    d[..n].copy_from_slice(&res[..n]);
                }
            }
            res.len() as i32
        }),
    )
}

/// Extracts Zoom-2 slice frames, 32-band ERB matrices, 96-bin linear harmonics, and 24 kHz
/// Kaiser-127 FIR micro-WAV samples from a standalone WAV buffer.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn chipforge_diag_slice_probe_wav(
    left: *const f32,
    right: *const f32,
    num_frames: usize,
    sample_rate: u32,
    start_sec: f32,
    end_sec: f32,
    num_cols: usize,
    out_frames: *mut NativeTimeSliceFrame,
    max_frames: usize,
    out_top_erb: *mut f32,
    out_mid_erb: *mut f32,
    out_mid_lin: *mut f32,
    out_wav_24k: *mut f32,
    max_wav_24k: usize,
    out_wav_len: *mut usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            let Some(l) = slice_from_raw_checked(left, num_frames) else {
                return -1;
            };
            let r = if right.is_null() {
                l
            } else if let Some(rs) = slice_from_raw_checked(right, num_frames) {
                rs
            } else {
                return -2;
            };
            let res = build_wav_slice_probe(l, r, sample_rate, start_sec, end_sec, num_cols);
            if max_frames > 0 && !out_frames.is_null() {
                if let Some(dst) = slice_from_raw_mut_checked(out_frames, max_frames) {
                    let n = res.frames.len().min(dst.len());
                    dst[..n].copy_from_slice(&res.frames[..n]);
                }
            }
            if !out_top_erb.is_null() && !res.top_erb32.is_empty() {
                if let Some(dst) = slice_from_raw_mut_checked(out_top_erb, res.top_erb32.len()) {
                    dst.copy_from_slice(&res.top_erb32);
                }
            }
            if !out_mid_erb.is_null() && !res.mid_erb32.is_empty() {
                if let Some(dst) = slice_from_raw_mut_checked(out_mid_erb, res.mid_erb32.len()) {
                    dst.copy_from_slice(&res.mid_erb32);
                }
            }
            if !out_mid_lin.is_null() && !res.mid_lin96.is_empty() {
                if let Some(dst) = slice_from_raw_mut_checked(out_mid_lin, res.mid_lin96.len()) {
                    dst.copy_from_slice(&res.mid_lin96);
                }
            }
            if !out_wav_len.is_null() {
                *out_wav_len = res.probe_wav_24k.len();
            }
            if max_wav_24k > 0 && !out_wav_24k.is_null() {
                if let Some(dst) = slice_from_raw_mut_checked(out_wav_24k, max_wav_24k) {
                    let n = res.probe_wav_24k.len().min(dst.len());
                    dst[..n].copy_from_slice(&res.probe_wav_24k[..n]);
                }
            }
            res.frames.len() as i32
        }),
    )
}

/// Extracts Zoom-2 slice frames, 32-band ERB matrices, 96-bin linear harmonics, and 24 kHz
/// Kaiser-127 FIR micro-WAV samples from an `.sng` (or A/B `.sng` + `.mid` + `.sf2`).
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn chipforge_diag_slice_probe_sng(
    song: *const NativeTrackerPreviewSong,
    config: *const NativeDiagCaptureConfig,
    attrs: *const NativeTickAttribution,
    attr_len: usize,
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    ctrls: *const MidiPreviewCtrl,
    num_ctrls: usize,
    start_sec: f32,
    end_sec: f32,
    num_cols: usize,
    target_voice: i8,
    target_channel: i8,
    out_frames: *mut NativeTimeSliceFrame,
    max_frames: usize,
    out_top_erb: *mut f32,
    out_mid_erb: *mut f32,
    out_mid_lin: *mut f32,
    out_wav_24k: *mut f32,
    max_wav_24k: usize,
    out_wav_len: *mut usize,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if song.is_null() {
                return -1;
            }
            let attr_slice = if attrs.is_null() || attr_len == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(attrs, attr_len) {
                s
            } else {
                return -2;
            };
            let cfg = if config.is_null() {
                DiagCaptureConfig::default()
            } else {
                DiagCaptureConfig::from(&*config)
            };
            let Some(slices) = TrackerSongSlices::from_ffi(&*song) else {
                return -3;
            };
            let sf2_str = if sf2_path.is_null() {
                ""
            } else {
                CStr::from_ptr(sf2_path).to_str().unwrap_or("")
            };
            let note_slice = if num_notes == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(notes, num_notes) {
                s
            } else {
                return -5;
            };
            let ctrl_slice = if num_ctrls == 0 {
                &[]
            } else if let Some(s) = slice_from_raw_checked(ctrls, num_ctrls) {
                s
            } else {
                return -6;
            };

            let Ok(res) = run_sng_or_ab_slice_probe(
                &slices,
                &cfg,
                attr_slice,
                sf2_str,
                note_slice,
                ctrl_slice,
                SliceProbeWindow {
                    start_sec,
                    end_sec,
                    num_cols,
                    target_voice,
                    target_channel,
                },
            ) else {
                return -4;
            };

            if max_frames > 0 && !out_frames.is_null() {
                if let Some(dst) = slice_from_raw_mut_checked(out_frames, max_frames) {
                    let n = res.frames.len().min(dst.len());
                    dst[..n].copy_from_slice(&res.frames[..n]);
                }
            }
            if !out_top_erb.is_null() && !res.top_erb32.is_empty() {
                if let Some(dst) = slice_from_raw_mut_checked(out_top_erb, res.top_erb32.len()) {
                    dst.copy_from_slice(&res.top_erb32);
                }
            }
            if !out_mid_erb.is_null() && !res.mid_erb32.is_empty() {
                if let Some(dst) = slice_from_raw_mut_checked(out_mid_erb, res.mid_erb32.len()) {
                    dst.copy_from_slice(&res.mid_erb32);
                }
            }
            if !out_mid_lin.is_null() && !res.mid_lin96.is_empty() {
                if let Some(dst) = slice_from_raw_mut_checked(out_mid_lin, res.mid_lin96.len()) {
                    dst.copy_from_slice(&res.mid_lin96);
                }
            }
            if !out_wav_len.is_null() {
                *out_wav_len = res.probe_wav_24k.len();
            }
            if max_wav_24k > 0 && !out_wav_24k.is_null() {
                if let Some(dst) = slice_from_raw_mut_checked(out_wav_24k, max_wav_24k) {
                    let n = res.probe_wav_24k.len().min(dst.len());
                    dst[..n].copy_from_slice(&res.probe_wav_24k[..n]);
                }
            }
            res.frames.len() as i32
        }),
    )
}

/// Renders a raw 25-byte `$D400..$D418` register trace (e.g. HVSC `.sid`) through `StatefulSidChip`
/// @ 48 kHz and outputs `[P50, P90, P95, P98]` for Sharpness, Prominence, and Non-Arp Roughness.
///
/// # Safety
/// All non-null pointers must be valid, aligned, and readable/writable for their stated counts.
#[no_mangle]
pub unsafe extern "C" fn chipforge_diag_render_reg_frames_stats(
    reg_frames: *const u8,
    num_frames: usize,
    frame_hz: f64,
    is_6581: u8,
    out_sharp_pcts: *mut f32,
    out_prom_pcts: *mut f32,
    out_rough_pcts: *mut f32,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            let total_bytes = match num_frames.checked_mul(25) {
                Some(b) => b,
                None => return -1,
            };
            let Some(s) = slice_from_raw_checked(reg_frames, total_bytes) else {
                return -1;
            };
            let Ok((sharp, prom, rough)) =
                compute_reg_frames_calibration_stats(s, num_frames, frame_hz, is_6581 != 0)
            else {
                return -2;
            };
            if let Some(d) = slice_from_raw_mut_checked(out_sharp_pcts, 4) {
                d.copy_from_slice(&sharp);
            }
            if let Some(d) = slice_from_raw_mut_checked(out_prom_pcts, 4) {
                d.copy_from_slice(&prom);
            }
            if let Some(d) = slice_from_raw_mut_checked(out_rough_pcts, 4) {
                d.copy_from_slice(&rough);
            }
            0
        }),
    )
}

/// C-ABI entry point evaluating `NativeQualityProfile` for one candidate/reference mono WAV pair.
///
/// # Safety
/// `cand_ptr`, `ref_ptr`, and `out_profile` must be valid for `len` floats / 1 struct respectively.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_quality_profile(
    cand_ptr: *const f32,
    ref_ptr: *const f32,
    len: usize,
    sample_rate: u32,
    gate_sec: f32,
    out_profile: *mut NativeQualityProfile,
) -> i32 {
    ffi_guard(
        -99,
        AssertUnwindSafe(|| {
            if cand_ptr.is_null() || ref_ptr.is_null() || out_profile.is_null() {
                return -1;
            }
            if len < 64 {
                return -2;
            }
            let Some(cand) = slice_from_raw_checked(cand_ptr, len) else {
                return -1;
            };
            let Some(ref_w) = slice_from_raw_checked(ref_ptr, len) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_profile, 1) else {
                return -1;
            };
            let Some(profile) = eval_quality_profile(cand, ref_w, sample_rate, gate_sec) else {
                return -2;
            };
            out_slice[0] = profile;
            0
        }),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ffi_struct_layouts_match_spec() {
        assert_eq!(std::mem::size_of::<NativeTickAttribution>(), 20);
        assert_eq!(std::mem::align_of::<NativeTickAttribution>(), 4);
        assert_eq!(std::mem::size_of::<NativeDiagCaptureConfig>(), 28);
        assert_eq!(std::mem::align_of::<NativeDiagCaptureConfig>(), 4);
        assert_eq!(std::mem::size_of::<NativeDiagCaptureReport>(), 216);
        assert_eq!(std::mem::align_of::<NativeDiagCaptureReport>(), 8);
    }

    #[test]
    fn chipforge_diag_analyze_wav_rejects_null_left_with_nonzero_frames() {
        let mut hygiene = NativeWavHygieneReport::default();
        let rc = unsafe {
            chipforge_diag_analyze_wav(
                std::ptr::null(),
                std::ptr::null(),
                64,
                48_000,
                &mut hygiene,
                std::ptr::null_mut(),
                0,
            )
        };
        assert_eq!(rc, -1);

        let rc_empty = unsafe {
            chipforge_diag_analyze_wav(
                std::ptr::null(),
                std::ptr::null(),
                0,
                48_000,
                &mut hygiene,
                std::ptr::null_mut(),
                0,
            )
        };
        assert_eq!(rc_empty, 0);
        assert_eq!(hygiene.sample_rate, 48_000);
    }

    struct MiniFfiSong {
        chip_is_6581: [u8; 1],
        row_times: Vec<f64>,
        rows: Vec<crate::audio_player::NativeTrackerPreviewRow>,
        insts: Vec<crate::audio_player::NativeTrackerPreviewInst>,
        wt_l: Vec<u8>,
        wt_r: Vec<u8>,
    }

    impl MiniFfiSong {
        fn new() -> Self {
            use crate::audio_player::{NativeTrackerPreviewInst, NativeTrackerPreviewRow};
            let total_rows = 4usize;
            let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
            let mut rows = vec![
                NativeTrackerPreviewRow {
                    note: 0xBD,
                    inst: 0,
                    cmd: 0,
                    data: 0,
                };
                3 * total_rows
            ];
            rows[0] = NativeTrackerPreviewRow {
                note: 0x60 + 48,
                inst: 1,
                cmd: 0,
                data: 0,
            };
            let insts = vec![NativeTrackerPreviewInst {
                ad: 0x08,
                sr: 0xF0,
                gate_timer: 0x02,
                first_wave: 0x09,
                wt_ptr: 1,
                ..Default::default()
            }];
            Self {
                chip_is_6581: [0],
                row_times,
                rows,
                insts,
                wt_l: vec![0x21, 0xFF],
                wt_r: vec![0x00, 0x00],
            }
        }

        fn as_native(&self) -> NativeTrackerPreviewSong {
            NativeTrackerPreviewSong {
                num_sids: 1,
                multispeed: 1,
                sample_rate: 48_000,
                muted_voice_mask: 0,
                is_ntsc: 0,
                _pad0: 0,
                chip_is_6581: self.chip_is_6581.as_ptr(),
                total_rows: self.row_times.len() - 1,
                row_times: self.row_times.as_ptr(),
                rows: self.rows.as_ptr(),
                insts: self.insts.as_ptr(),
                num_insts: self.insts.len(),
                wt_l: self.wt_l.as_ptr(),
                wt_r: self.wt_r.as_ptr(),
                wt_len: self.wt_l.len(),
                pt_l: std::ptr::null(),
                pt_r: std::ptr::null(),
                pt_len: 0,
                ft_l: std::ptr::null(),
                ft_r: std::ptr::null(),
                ft_len: 0,
                st_l: std::ptr::null(),
                st_r: std::ptr::null(),
                st_len: 0,
            }
        }
    }

    #[test]
    fn diag_capture_analyze_sng_and_ab_ffi_roundtrip_and_null_guards() {
        let mini = MiniFfiSong::new();
        let song = mini.as_native();
        let mut report = NativeDiagCaptureReport::default();

        // Null guards
        assert_eq!(
            unsafe { chipforge_diag_capture_sng(std::ptr::null(), std::ptr::null(), std::ptr::null(), 0, &mut report) },
            -1
        );
        assert_eq!(
            unsafe { chipforge_diag_capture_sng(&song, std::ptr::null(), std::ptr::null(), 0, std::ptr::null_mut()) },
            -1
        );
        assert_eq!(
            unsafe {
                chipforge_diag_capture_ab(
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    0,
                    &mut report,
                )
            },
            -1
        );
        assert_eq!(
            unsafe {
                chipforge_diag_analyze_sng(
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    &mut report,
                    std::ptr::null_mut(),
                    0,
                )
            },
            -1
        );
        let mut ab_metrics = NativeAbMetrics::default();
        assert_eq!(
            unsafe {
                chipforge_diag_analyze_ab(
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    0,
                    &mut report,
                    &mut ab_metrics,
                    std::ptr::null_mut(),
                    0,
                )
            },
            -1
        );

        // Happy-path capture_sng
        let cfg = NativeDiagCaptureConfig {
            sample_rate: 48_000,
            stereo_mode: 0,
            normalize_lufs: 0,
            _pad0: 0,
            target_lufs: -16.0,
            preroll_ms: 50,
            lfsr_seed: 0x5A7E_3C19,
            loop_row: -1,
            loop_wrap_ms: 0,
        };
        assert_eq!(
            unsafe { chipforge_diag_capture_sng(&song, &cfg, std::ptr::null(), 0, &mut report) },
            0
        );
        assert_eq!(report.sample_rate, 48_000);
        assert_eq!(report.num_sids, 1);
        assert!(report.total_frames > 0);
        assert!(report.voice_post_rms[0] > 1e-3);

        // Happy-path capture_ab (no external SF2 -> reference skipped cleanly)
        let mut ab_rep = NativeDiagCaptureReport::default();
        assert_eq!(
            unsafe {
                chipforge_diag_capture_ab(
                    &song,
                    &cfg,
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    0,
                    &mut ab_rep,
                )
            },
            0
        );
        assert_eq!(ab_rep.total_frames, report.total_frames);
        assert_eq!(ab_rep.active_ref_channel_mask, 0);

        // Happy-path analyze_sng + analyze_ab
        let mut spans = vec![NativeDefectSpan::default(); 32];
        let mut sng_rep = NativeDiagCaptureReport::default();
        let n_sng = unsafe {
            chipforge_diag_analyze_sng(
                &song,
                &cfg,
                std::ptr::null(),
                0,
                &mut sng_rep,
                spans.as_mut_ptr(),
                spans.len(),
            )
        };
        assert!(n_sng >= 0, "analyze_sng failed: {n_sng}");

        let mut ab_rep2 = NativeDiagCaptureReport::default();
        let n_ab = unsafe {
            chipforge_diag_analyze_ab(
                &song,
                &cfg,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &mut ab_rep2,
                &mut ab_metrics,
                spans.as_mut_ptr(),
                spans.len(),
            )
        };
        assert!(n_ab >= 0, "analyze_ab failed: {n_ab}");
        assert_eq!(ab_rep2.active_ref_channel_mask, 0);
        assert!(ab_metrics.windowed_chroma_cosine_mean.is_finite());
    }

    #[test]
    fn diag_render_ab_wavs_downsample_slice_probes_reg_stats_and_quality_profile_ffi() {
        let mini = MiniFfiSong::new();
        let song = mini.as_native();
        let cfg = NativeDiagCaptureConfig {
            sample_rate: 48_000,
            stereo_mode: 0,
            normalize_lufs: 0,
            _pad0: 0,
            target_lufs: -16.0,
            preroll_ms: 50,
            lfsr_seed: 0x5A7E_3C19,
            loop_row: -1,
            loop_wrap_ms: 0,
        };

        // 1. chipforge_diag_render_ab_wavs
        assert_eq!(
            unsafe {
                chipforge_diag_render_ab_wavs(
                    std::ptr::null(),
                    &cfg,
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    0,
                )
            },
            -1
        );
        let tmp_wav = std::env::temp_dir().join(format!("cf_diag_ab_test_{}.wav", std::process::id()));
        let c_wav = std::ffi::CString::new(tmp_wav.to_string_lossy().as_bytes()).unwrap();
        let rc_wav = unsafe {
            chipforge_diag_render_ab_wavs(
                &song,
                &cfg,
                c_wav.as_ptr(),
                std::ptr::null(),
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
            )
        };
        assert_eq!(rc_wav, 0);
        let meta = std::fs::metadata(&tmp_wav).expect("rendered WAV must exist");
        assert!(meta.len() > 44, "rendered WAV must contain audio frames");
        let _ = std::fs::remove_file(&tmp_wav);

        // 2. chipforge_diag_downsample_24k_kaiser127
        assert_eq!(
            unsafe { chipforge_diag_downsample_24k_kaiser127(std::ptr::null(), 100, 48_000, std::ptr::null_mut(), 0) },
            -1
        );
        let src_48k: Vec<f32> = (0..4800)
            .map(|i| 0.5 * (std::f32::consts::TAU * 1000.0 * (i as f32) / 48_000.0).sin())
            .collect();
        let mut dst_24k = vec![0.0_f32; 4800];
        let ds_len = unsafe {
            chipforge_diag_downsample_24k_kaiser127(
                src_48k.as_ptr(),
                src_48k.len(),
                48_000,
                dst_24k.as_mut_ptr(),
                dst_24k.len(),
            )
        };
        assert!((2300..=2500).contains(&ds_len), "expected ~2400 samples, got {ds_len}");

        // 3. chipforge_diag_slice_probe_wav & positive chipforge_diag_analyze_wav
        let mut hygiene = NativeWavHygieneReport::default();
        let mut spans = vec![NativeDefectSpan::default(); 8];
        let n_wav = unsafe {
            chipforge_diag_analyze_wav(
                src_48k.as_ptr(),
                src_48k.as_ptr(),
                src_48k.len(),
                48_000,
                &mut hygiene,
                spans.as_mut_ptr(),
                spans.len(),
            )
        };
        assert!(n_wav >= 0);
        assert!(hygiene.integrated_lufs > -30.0);

        let cols = 8usize;
        let mut frames = vec![NativeTimeSliceFrame::default(); 64];
        let mut top_erb = vec![0.0_f32; cols * 32];
        let mut mid_erb = vec![0.0_f32; cols * 32];
        let mut mid_lin = vec![0.0_f32; cols * 96];
        let mut wav_24k = vec![0.0_f32; 4800];
        let mut wav_len = 0usize;
        assert_eq!(
            unsafe {
                chipforge_diag_slice_probe_wav(
                    std::ptr::null(),
                    std::ptr::null(),
                    100,
                    48_000,
                    0.0,
                    0.1,
                    cols,
                    frames.as_mut_ptr(),
                    frames.len(),
                    top_erb.as_mut_ptr(),
                    mid_erb.as_mut_ptr(),
                    mid_lin.as_mut_ptr(),
                    wav_24k.as_mut_ptr(),
                    wav_24k.len(),
                    &mut wav_len,
                )
            },
            -1
        );
        let n_frames_wav = unsafe {
            chipforge_diag_slice_probe_wav(
                src_48k.as_ptr(),
                src_48k.as_ptr(),
                src_48k.len(),
                48_000,
                0.0,
                0.1,
                cols,
                frames.as_mut_ptr(),
                frames.len(),
                top_erb.as_mut_ptr(),
                mid_erb.as_mut_ptr(),
                mid_lin.as_mut_ptr(),
                wav_24k.as_mut_ptr(),
                wav_24k.len(),
                &mut wav_len,
            )
        };
        assert!(n_frames_wav > 0);
        assert!(wav_len > 1000);

        // 4. chipforge_diag_slice_probe_sng
        assert_eq!(
            unsafe {
                chipforge_diag_slice_probe_sng(
                    std::ptr::null(),
                    &cfg,
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    0,
                    0.0,
                    0.3,
                    cols,
                    0,
                    -1,
                    frames.as_mut_ptr(),
                    frames.len(),
                    top_erb.as_mut_ptr(),
                    mid_erb.as_mut_ptr(),
                    mid_lin.as_mut_ptr(),
                    wav_24k.as_mut_ptr(),
                    wav_24k.len(),
                    &mut wav_len,
                )
            },
            -1
        );
        let n_frames_sng = unsafe {
            chipforge_diag_slice_probe_sng(
                &song,
                &cfg,
                std::ptr::null(),
                0,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                0.0,
                0.3,
                cols,
                0,
                -1,
                frames.as_mut_ptr(),
                frames.len(),
                top_erb.as_mut_ptr(),
                mid_erb.as_mut_ptr(),
                mid_lin.as_mut_ptr(),
                wav_24k.as_mut_ptr(),
                wav_24k.len(),
                &mut wav_len,
            )
        };
        assert!(n_frames_sng > 0);
        assert!(wav_len > 0);

        // 5. chipforge_diag_render_reg_frames_stats
        assert_eq!(
            unsafe {
                chipforge_diag_render_reg_frames_stats(
                    std::ptr::null(),
                    5,
                    50.0,
                    0,
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                )
            },
            -1
        );
        let mut regs = vec![0u8; 10 * 25];
        for fi in 0..10 {
            let b = fi * 25;
            regs[b] = 0x25;
            regs[b + 1] = 0x11;
            regs[b + 3] = 0x08;
            regs[b + 4] = 0x21;
            regs[b + 5] = 0x08;
            regs[b + 6] = 0xF0;
            regs[b + 22] = 0xFF;
            regs[b + 24] = 0x0F;
        }
        let mut sharp_p = [0.0_f32; 4];
        let mut prom_p = [0.0_f32; 4];
        let mut rough_p = [0.0_f32; 4];
        assert_eq!(
            unsafe {
                chipforge_diag_render_reg_frames_stats(
                    regs.as_ptr(),
                    10,
                    50.0,
                    0,
                    sharp_p.as_mut_ptr(),
                    prom_p.as_mut_ptr(),
                    rough_p.as_mut_ptr(),
                )
            },
            0
        );
        assert!(sharp_p[0] > 0.0 && sharp_p[0] <= sharp_p[3]);

        // 6. chipforge_eval_quality_profile
        let mut qp = NativeQualityProfile::default();
        assert_eq!(
            unsafe {
                chipforge_eval_quality_profile(
                    std::ptr::null(),
                    src_48k.as_ptr(),
                    src_48k.len(),
                    48_000,
                    0.08,
                    &mut qp,
                )
            },
            -1
        );
        assert_eq!(
            unsafe {
                chipforge_eval_quality_profile(
                    src_48k.as_ptr(),
                    src_48k.as_ptr(),
                    16,
                    48_000,
                    0.08,
                    &mut qp,
                )
            },
            -2
        );
        let qp_cand: Vec<f32> = (0..24_000)
            .map(|i| 0.5 * (std::f32::consts::TAU * 440.0 * (i as f32) / 24_000.0).sin())
            .collect();
        assert_eq!(
            unsafe {
                chipforge_eval_quality_profile(
                    qp_cand.as_ptr(),
                    qp_cand.as_ptr(),
                    qp_cand.len(),
                    24_000,
                    0.85,
                    &mut qp,
                )
            },
            0
        );
        assert!(qp.erb_early_sustain < 1e-4 && qp.sustain_dropout_frac < 1e-4);
    }
}
