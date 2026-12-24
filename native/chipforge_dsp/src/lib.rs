pub mod audio_player;
pub mod autotune;
pub mod cuda_backend;
pub mod diagnostics;
pub mod drums;
pub mod live_synth;
pub mod loss;
pub mod nn_seed;
pub mod resid_fp;
pub mod sf2_synth;
pub mod shared_opt;
pub mod sid_model;

use audio_player::{
    audio_status, export_current_wav, get_scope_and_spectrum, get_scope_and_spectrum_at,
    load_pcm_buffer, pause_audio, play_audio, render_midi_preview_pcm, render_sid_preview_pcm,
    seek_audio, set_audio_loop, set_audio_speed, stop_audio, MidiPreviewCtrl, MidiPreviewNote, SidPreviewNote,
};
pub use audio_player::{
    NativeTrackerPreviewInst, NativeTrackerPreviewRow, NativeTrackerPreviewSong,
};
pub use live_synth::SidSynthPatch;

use autotune::{
    coordinate_descent_polish_ex, eval_cross_matrix_buckets_ms_ex,
    eval_cross_sid_tiers_batch_ms_ex, eval_filter_grid_parallel, eval_genome_filter_pairs_ms_ex,
    eval_single_genome_ex, eval_single_genome_ms_ex, eval_single_genome_ms_ex_with_fine_am, focused_48k_coord_polish,
    ms_u8, optimize_instrument_multi_seed_pairs_ex, optimize_instrument_sa, optimize_instrument_sa_ex,
    optimize_instrument_sa_multi_seed_ex, optimize_instrument_sa_top_k,
    optimize_melodic_same_chip_ex, refine_cross_sid_mod_variants_ex,
    refine_cross_sid_variants_with_buckets_ex, refine_filtered_1v_ex,
    refine_instrument_variants_ex, refine_legato_retrigger, render_cross_sid_mix,
    render_cross_sid_mix_exact, render_cross_sid_mix_stereo, render_cross_sid_mix_with_peak,
    should_use_rayon,
    trim_preroll_silence, CrossSidVariantsResult, InstrumentVariantsResult, NoteSample,
    SearchOptions,
};
use drums::{
    eval_drum_cross_sid_loss, optimize_drum_all_tiers_ex, optimize_drum_cross_sid_2v,
    optimize_drum_cross_sid_3v, optimize_drum_patch_ex, optimize_drum_same_chip_2v, Drum2SidResult,
    Drum3SidResult,
};
use loss::{
    compute_audio_features, compute_audio_features_with_peak, compute_extra_layers_pitch_penalty,
    compute_patch_loss_ms, eval_fine_am_ring_penalty, AudioFeatures, RESID_PATCH_FLAG_IS_REF,
};
use once_cell::sync::Lazy;
use rayon::prelude::*;
use resid_fp::downsample_2x_butterworth;
use sf2_synth::{
    get_sf2_drum_note_hash, get_sf2_program_keyrange, render_fallback_probe,
    render_sf2_combo_probe, render_sf2_probe_with_vel, Sf2MixLayer,
};
use shared_opt::active_filter_opt;
pub use sid_model::{
    render_sidfont_sequence_stereo, FastGt2SidRenderer, FilterSpec, SequenceLayerSpec, SidGenome,
    SidSequenceNote, SidSequenceTier,
};
use std::collections::HashMap;
use std::ffi::CStr;
use std::os::raw::c_char;
use std::panic::{catch_unwind, AssertUnwindSafe, UnwindSafe};
use std::slice;
use std::sync::Mutex;

static REF_FEATS_CACHE: Lazy<Mutex<HashMap<u64, AudioFeatures>>> =
    Lazy::new(|| Mutex::new(HashMap::with_capacity(256)));

fn hash_ref_feat_key(w: &[f32], sr: u32, midi_pitch: i32, gate_sec: f64) -> u64 {
    let mut h = 0xCBF2_9CE4_8422_2325u64;
    let mix = |h: &mut u64, v: u64| {
        *h ^= v;
        *h = h.wrapping_mul(0x0100_0000_01B3);
    };
    mix(&mut h, sr as u64);
    mix(&mut h, (midi_pitch as u32) as u64);
    mix(&mut h, (gate_sec * 1000.0).round() as u64);
    mix(&mut h, w.len() as u64);
    let n = w.len();
    let head = n.min(64);
    for &s in &w[..head] {
        mix(&mut h, s.to_bits() as u64);
    }
    if n > 64 {
        let mid_start = (n / 2).saturating_sub(32);
        let mid_end = (mid_start + 64).min(n);
        for &s in &w[mid_start..mid_end] {
            mix(&mut h, s.to_bits() as u64);
        }
        let tail_start = n.saturating_sub(64);
        for &s in &w[tail_start..] {
            mix(&mut h, s.to_bits() as u64);
        }
    }
    h
}

fn compute_audio_features_cached(
    w: &[f32],
    sr: u32,
    midi_pitch: i32,
    eff_gate: f64,
) -> AudioFeatures {
    let key = hash_ref_feat_key(w, sr, midi_pitch, eff_gate);
    if let Ok(guard) = REF_FEATS_CACHE.lock() {
        if let Some(hit) = guard.get(&key) {
            return hit.clone();
        }
    }
    let feat = compute_audio_features(w, sr, midi_pitch, Some(eff_gate), 1.0);
    if let Ok(mut guard) = REF_FEATS_CACHE.lock() {
        if guard.len() >= 2048 {
            guard.clear();
        }
        guard.insert(key, feat.clone());
    }
    feat
}

fn ffi_guard<T>(default: T, f: impl FnOnce() -> T + UnwindSafe) -> T {
    catch_unwind(f).unwrap_or(default)
}

unsafe fn slice_from_raw_checked<'a, T>(ptr: *const T, len: usize) -> Option<&'a [T]> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let bytes = len.checked_mul(std::mem::size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    if (ptr as usize) % std::mem::align_of::<T>() != 0 {
        return None;
    }
    Some(slice::from_raw_parts(ptr, len))
}

unsafe fn slice_from_raw_mut_checked<'a, T>(ptr: *mut T, len: usize) -> Option<&'a mut [T]> {
    if ptr.is_null() || len == 0 {
        return None;
    }
    let bytes = len.checked_mul(std::mem::size_of::<T>())?;
    if bytes > isize::MAX as usize {
        return None;
    }
    if (ptr as usize) % std::mem::align_of::<T>() != 0 {
        return None;
    }
    Some(slice::from_raw_parts_mut(ptr, len))
}

unsafe fn write_f32_out(wav: &[f32], out_buf: *mut f32, out_len: usize) -> usize {
    let Some(dst) = slice_from_raw_mut_checked(out_buf, out_len) else {
        return wav.len();
    };
    let copy_n = wav.len().min(dst.len());
    dst[..copy_n].copy_from_slice(&wav[..copy_n]);
    copy_n
}

unsafe fn build_scope_slices<'a>(
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) -> (&'a mut [f32], &'a mut [f32]) {
    let s_slice = slice_from_raw_mut_checked(out_scope, scope_len).unwrap_or(&mut []);
    let b_slice = slice_from_raw_mut_checked(out_bins, num_bins).unwrap_or(&mut []);
    (s_slice, b_slice)
}

#[no_mangle]
pub extern "C" fn chipforge_dsp_version() -> u32 {
    ffi_guard(0, AssertUnwindSafe(|| 1))
}

#[no_mangle]
pub extern "C" fn chipforge_cuda_available() -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if cuda_backend::global_cuda_engine().is_some() {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_set_worker_slot(slot: i32) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            autotune::set_worker_slot(slot);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_get_worker_subprogress(slot: i32) -> u64 {
    ffi_guard(0, AssertUnwindSafe(|| autotune::get_worker_subprogress(slot)))
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_get_worker_detail(
    slot: i32,
    out_step_temp: *mut u64,
    out_top_losses: *mut f32,
    max_losses: i32,
) -> i32 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let cap = if max_losses > 0 && !out_top_losses.is_null() {
                (max_losses as usize).min(8)
            } else {
                0
            };
            let mut buf = [0.0f32; 8];
            let (packed, cnt) = autotune::get_worker_detail(slot, &mut buf[..cap]);
            if !out_step_temp.is_null() {
                *out_step_temp = packed;
            }
            for i in 0..cnt {
                *out_top_losses.add(i) = buf[i];
            }
            cnt as i32
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_midi_preview(
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    ctrls: *const MidiPreviewCtrl,
    num_ctrls: usize,
    sample_rate: u32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.clamp(22050, 192_000);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return load_pcm_buffer(Vec::new(), sr);
            };
            let ctrl_slice: &[MidiPreviewCtrl] = if num_ctrls == 0 {
                &[]
            } else {
                let Some(slice) = slice_from_raw_checked(ctrls, num_ctrls) else {
                    return load_pcm_buffer(Vec::new(), sr);
                };
                slice
            };
            let sf2_opt = if sf2_path.is_null() {
                None
            } else {
                CStr::from_ptr(sf2_path).to_str().ok()
            };
            let pcm = render_midi_preview_pcm(sf2_opt, note_slice, ctrl_slice, sr);
            load_pcm_buffer(pcm, sr)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview(
    notes: *const SidPreviewNote,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.clamp(22050, 192_000);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return load_pcm_buffer(Vec::new(), sr);
            };
            let pcm = render_sid_preview_pcm(note_slice, sr, is_6581 != 0, multispeed);
            load_pcm_buffer(pcm, sr)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_voices(
    notes: *const SidPreviewNote,
    voice_indices: *const u8,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.clamp(22050, 192_000);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return audio_player::load_pcm_buffer(Vec::new(), sr);
            };
            let v_slice = slice_from_raw_checked(voice_indices, num_notes).unwrap_or(&[]);
            let (pcm, voices) = audio_player::render_sid_preview_pcm_with_voices(
                note_slice,
                v_slice,
                sr,
                is_6581 != 0,
                multispeed,
            );
            audio_player::load_pcm_buffer_with_voices(pcm, voices, sr)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_voices_progressive(
    notes: *const SidPreviewNote,
    voice_indices: *const u8,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.clamp(22050, 192_000);
            let Some(note_slice) = slice_from_raw_checked(notes, num_notes) else {
                return audio_player::load_pcm_buffer(Vec::new(), sr);
            };
            let v_slice = slice_from_raw_checked(voice_indices, num_notes).unwrap_or(&[]);
            audio_player::load_sid_preview_voices_progressive(
                note_slice,
                v_slice,
                sr,
                is_6581 != 0,
                multispeed,
            )
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_chips_progressive(
    song: *const NativeTrackerPreviewSong,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if song.is_null() {
                return audio_player::load_pcm_buffer(Vec::new(), 44100);
            }
            audio_player::load_sid_preview_chips_progressive(&*song)
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_voice_scope(
    voice_idx: u32,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(dst) = slice_from_raw_mut_checked(out_scope, scope_len) else {
                return 0;
            };
            if audio_player::get_voice_scope(voice_idx as usize, dst) {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_get_voice_ctrl(voice_idx: u32) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| audio_player::get_voice_ctrl(voice_idx as usize)),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_chip_scope(
    chip_idx: u32,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(dst) = slice_from_raw_mut_checked(out_scope, scope_len) else {
                return 0;
            };
            if audio_player::get_chip_scope(chip_idx as usize, dst) {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_voice_scope_at(
    voice_idx: u32,
    frame_pos: usize,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(dst) = slice_from_raw_mut_checked(out_scope, scope_len) else {
                return 0;
            };
            if audio_player::get_voice_scope_at(voice_idx as usize, frame_pos, dst) {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_get_voice_ctrl_at(voice_idx: u32, frame_pos: usize) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| audio_player::get_voice_ctrl_at(voice_idx as usize, frame_pos)),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_chip_scope_at(
    chip_idx: u32,
    frame_pos: usize,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(dst) = slice_from_raw_mut_checked(out_scope, scope_len) else {
                return 0;
            };
            if audio_player::get_chip_scope_at(chip_idx as usize, frame_pos, dst) {
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_chip_regs(
    chip_idx: u32,
    out_regs: *mut u8,
    len: u32,
) -> i32 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if len < 25 {
                return 0;
            }
            let Some(dst) = slice_from_raw_mut_checked(out_regs, len as usize) else {
                return 0;
            };
            if let Some(regs) = audio_player::get_chip_regs(chip_idx as usize) {
                dst[..25].copy_from_slice(&regs);
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_chip_regs_at(
    frame_idx: usize,
    chip_idx: u32,
    out_regs: *mut u8,
    len: u32,
) -> i32 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if len < 25 {
                return 0;
            }
            let Some(dst) = slice_from_raw_mut_checked(out_regs, len as usize) else {
                return 0;
            };
            if let Some(regs) = audio_player::get_chip_regs_at(chip_idx as usize, frame_idx) {
                dst[..25].copy_from_slice(&regs);
                1
            } else {
                0
            }
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_vice_stereo(mode: u8) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::set_vice_stereo_mode(mode);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_live_voice_mute_mask(mask: u16) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::set_live_voice_mute_mask(mask);
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_live_note_on(
    note: *const SidPreviewNote,
    inst_id: u16,
    velocity: f32,
    is_6581: u8,
    multispeed: i32,
    auto_release_sec: f32,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            if note.is_null() {
                return;
            }
            audio_player::live_note_on(
                &*note,
                inst_id,
                velocity,
                is_6581 != 0,
                multispeed,
                auto_release_sec,
            );
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_live_notes_on(
    notes: *const SidPreviewNote,
    inst_ids: *const u16,
    count: usize,
    key_pitch: i32,
    velocity: f32,
    is_6581: u8,
    multispeed: i32,
    auto_release_sec: f32,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let Some(slice) = slice_from_raw_checked(notes, count) else {
                return;
            };
            let id_slice = slice_from_raw_checked(inst_ids, count).unwrap_or(&[]);
            audio_player::live_notes_on(
                slice,
                id_slice,
                key_pitch,
                velocity,
                is_6581 != 0,
                multispeed,
                auto_release_sec,
            );
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_live_update_params(
    inst_id: u16,
    patch: *const SidSynthPatch,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            if patch.is_null() {
                return;
            }
            audio_player::live_update_params(inst_id, &*patch);
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_live_set_speed_table(
    st_l: *const u8,
    st_r: *const u8,
    len: usize,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let l_slice = slice_from_raw_checked(st_l, len).unwrap_or(&[]);
            let r_slice = slice_from_raw_checked(st_r, len).unwrap_or(&[]);
            audio_player::live_set_speed_table(l_slice, r_slice);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_live_note_off(pitch: i32) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::live_note_off(pitch);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_live_all_notes_off() {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            audio_player::live_all_notes_off();
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_stereo_pcm(
    pcm: *const f32,
    frames: usize,
    sample_rate: u32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(total_floats) = frames.checked_mul(2) else {
                stop_audio();
                return 0;
            };
            let Some(pcm_slice) = slice_from_raw_checked(pcm, total_floats) else {
                stop_audio();
                return 0;
            };
            audio_player::load_pcm_buffer(pcm_slice.to_vec(), sample_rate.max(8000))
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_audio_play() -> u8 {
    ffi_guard(0, AssertUnwindSafe(|| if play_audio() { 1 } else { 0 }))
}

#[no_mangle]
pub extern "C" fn chipforge_audio_pause() {
    ffi_guard((), AssertUnwindSafe(|| pause_audio()));
}

#[no_mangle]
pub extern "C" fn chipforge_audio_stop() {
    ffi_guard((), AssertUnwindSafe(|| stop_audio()));
}

#[no_mangle]
pub extern "C" fn chipforge_audio_seek(frame_index: usize) {
    ffi_guard((), AssertUnwindSafe(|| seek_audio(frame_index)));
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_status(
    out_frame: *mut usize,
    out_total_frames: *mut usize,
    out_sample_rate: *mut u32,
    out_is_playing: *mut u8,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let (pos, total, sr, playing) = audio_status();
            if !out_frame.is_null() {
                *out_frame = pos;
            }
            if !out_total_frames.is_null() {
                *out_total_frames = total;
            }
            if !out_sample_rate.is_null() {
                *out_sample_rate = sr;
            }
            if !out_is_playing.is_null() {
                *out_is_playing = if playing { 1 } else { 0 };
            }
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_buffered_frames() -> usize {
    ffi_guard(0, AssertUnwindSafe(|| audio_player::buffered_audio_frames()))
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_scope(
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let (s_slice, b_slice) = build_scope_slices(out_scope, scope_len, out_bins, num_bins);
            get_scope_and_spectrum(s_slice, b_slice);
        }),
    );
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_scope_at(
    frame_pos: usize,
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let (s_slice, b_slice) = build_scope_slices(out_scope, scope_len, out_bins, num_bins);
            get_scope_and_spectrum_at(frame_pos, s_slice, b_slice);
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_loop(start_frame: usize, end_frame: usize) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| set_audio_loop(start_frame, end_frame)),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_speed(speed_pct: u32) {
    ffi_guard((), AssertUnwindSafe(|| set_audio_speed(speed_pct)));
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_export_wav(path: *const c_char) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if path.is_null() {
                return 0;
            }
            let Ok(p_str) = CStr::from_ptr(path).to_str() else {
                return 0;
            };
            if export_current_wav(p_str).is_ok() {
                1
            } else {
                0
            }
        }),
    )
}

/// Synthesizes a single `SidGenome` note into `out_buf`.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome(
    genome: *const SidGenome,
    filter: *const FilterSpec,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    trim_test_f0: u8,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if genome.is_null() {
                return 0;
            }
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
            );
            if !out_env_peak.is_null() {
                *out_env_peak = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Synthesizes a single `SidGenome` note over an exact total duration (`total_sec > 0.0`, else
/// default `gate_sec + 0.45`) with optional AA decimation for exact 1:1 SF2/SID probe alignment
/// (including long dynamic drum tails up to `1.25 s`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_exact(
    genome: *const SidGenome,
    filter: *const FilterSpec,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    velocity_dyn: f32,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    trim_test_f0: u8,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if genome.is_null() {
                return 0;
            }
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };
            let exact_sec = if total_sec.is_finite() && total_sec > 0.0 {
                Some((total_sec as f64).min(4.0))
            } else {
                None
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome_with_len_exact_ex(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
                enable_aa_decimation != 0,
                exact_sec,
                exact_sec,
            );
            if !out_env_peak.is_null() {
                *out_env_peak = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Synthesizes a single `SidGenome` note into `out_buf` WITHOUT `peak > 1.0` normalization,
/// preserving real hardware filter resonance gain for loudness profiling and polyphonic mix evaluation.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_raw(
    genome: *const SidGenome,
    filter: *const FilterSpec,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    trim_test_f0: u8,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if genome.is_null() {
                return 0;
            }
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, env_peak) = renderer.synthesize_genome_raw(
                g,
                midi_pitch,
                gate_sec as f64,
                velocity_dyn as f64,
                voices_mode,
                f_opt,
                trim_test_f0 != 0,
            );
            if !out_env_peak.is_null() {
                *out_env_peak = env_peak;
            }
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Evaluates psychoacoustic patch loss between reference audio buffers and a candidate `SidGenome`.
/// Returns a negative value (`-1.0`) if input pointers are invalid.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_loss(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genome: *const SidGenome,
    filter: *const FilterSpec,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            chipforge_eval_loss_ex(
                ref_wavs,
                ref_lens,
                samples,
                num_samples,
                genome,
                filter,
                sample_rate,
                is_6581,
                multispeed,
                voices_mode,
                brightness,
                0,
                0,
            )
        }),
    )
}

unsafe fn build_ref_feats_from_ptrs(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> Option<Vec<AudioFeatures>> {
    let num_samples = samp_slice.len();
    let wav_ptrs = slice_from_raw_checked(ref_wavs, num_samples)?;
    let lens = slice_from_raw_checked(ref_lens, num_samples)?;
    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        let w_raw = slice_from_raw_checked(wav_ptrs[i], lens[i])?;
        let (w, effective_gate) = if enable_onset_align {
            let w_trim = trim_preroll_silence(w_raw, sample_rate);
            let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
            let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
            let eff_g = ((samp_slice[i].gate_sec as f64) - trim_sec).max(0.05);
            (w_trim, eff_g)
        } else {
            (w_raw, samp_slice[i].gate_sec as f64)
        };
        ref_feats.push(compute_audio_features_cached(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            effective_gate,
        ));
    }
    Some(ref_feats)
}

unsafe fn collect_layer_tuples<'a>(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
) -> Option<Vec<(&'a SidGenome, Option<&'a FilterSpec>, f32, u8)>> {
    let g_slice = slice_from_raw_checked(genomes, num_layers)?;
    let f_slice = slice_from_raw_checked(filters, num_layers);
    let d_slice = slice_from_raw_checked(detunes_cents, num_layers);
    let v_slice = slice_from_raw_checked(layer_vols, num_layers);
    let mut layers = Vec::with_capacity(num_layers);
    for k in 0..num_layers {
        let f_opt = f_slice.and_then(|fs| (fs[k].filt_enabled != 0).then_some(&fs[k]));
        let det = d_slice.map_or(0.0, |ds| ds[k]);
        let vol = v_slice.map_or(15, |vs| vs[k]);
        layers.push((&g_slice[k], f_opt, det, vol));
    }
    Some(layers)
}

unsafe fn collect_sequence_layer_specs(
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
) -> Option<Vec<SequenceLayerSpec>> {
    let g_slice = slice_from_raw_checked(layer_genomes, n_layers)?;
    let f_slice = slice_from_raw_checked(layer_filters, n_layers);
    let d_slice = slice_from_raw_checked(layer_detune_cents, n_layers);
    let v_slice = slice_from_raw_checked(layer_vols, n_layers);
    let mut layer_specs = Vec::with_capacity(n_layers);
    for k in 0..n_layers {
        layer_specs.push(SequenceLayerSpec {
            genome: g_slice[k],
            filter: f_slice.map_or_else(FilterSpec::default, |fs| fs[k]),
            detune_cents: d_slice.map_or(0.0, |ds| ds[k]),
            vol: v_slice.map_or(15, |vs| vs[k]),
        });
    }
    Some(layer_specs)
}

/// Extended version of `chipforge_eval_loss` supporting anti-aliased decimation (`enable_aa_decimation`)
/// and onset pre-roll alignment (`enable_onset_align`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_loss_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genome: *const SidGenome,
    filter: *const FilterSpec,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            if genome.is_null() {
                return -1.0;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1.0;
            };
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };

            let Some(ref_feats) = build_ref_feats_from_ptrs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1.0;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            eval_single_genome_ms_ex(
                g,
                samp_slice,
                &ref_feats,
                f_opt,
                voices_mode,
                multispeed,
                brightness,
                &renderer,
                enable_aa_decimation != 0,
                false,
            )
        }),
    )
}

/// Batch-evaluates `pair_count` `(SidGenome, FilterSpec)` pairs against a shared set of
/// `sample_count` reference audio buffers, computing `ref_feats` once.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_genome_loss_batch_ex(
    refs_ptrs: *const *const f32,
    refs_lens: *const usize,
    samples: *const NoteSample,
    sample_count: usize,
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    pair_count: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
    out_losses: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample_count == 0
                || sample_count > 64
                || pair_count == 0
                || pair_count > 65536
                || sample_rate == 0
                || !brightness.is_finite()
            {
                return -1;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, sample_count) else {
                return -1;
            };
            let Some(gen_slice) = slice_from_raw_checked(genomes, pair_count) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(filters, pair_count) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_losses, pair_count) else {
                return -1;
            };
            let Some(ref_feats) = build_ref_feats_from_ptrs(
                refs_ptrs,
                refs_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1;
            };

            let mut pairs = Vec::with_capacity(pair_count);
            for i in 0..pair_count {
                pairs.push((gen_slice[i], filt_slice[i]));
            }
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let aa_decim = enable_aa_decimation != 0;
            let use_par = autotune::use_rayon_parallel();
            let losses = eval_genome_filter_pairs_ms_ex(
                &pairs,
                samp_slice,
                &ref_feats,
                voices_mode,
                multispeed,
                brightness,
                &renderer,
                aa_decim,
                use_par,
                false,
            );
            if losses.len() != out_slice.len() {
                return -1;
            }
            out_slice.copy_from_slice(&losses);
            0
        }),
    )
}

/// Evaluates current psychoacoustic patch loss for 1-layer (dry, filtered, Same-Chip 2V/3V)
/// or multi-layer Cross-SID (2V/3V) melodic tiers against `ref_wavs`.
/// Returns `-1.0` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_cross_sid_loss_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return -1.0;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1.0;
            };
            let Some(ref_feats) = build_ref_feats_from_ptrs(
                ref_wavs,
                ref_lens,
                samp_slice,
                sample_rate,
                enable_onset_align != 0,
            ) else {
                return -1.0;
            };
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detunes_cents, layer_vols, num_layers)
            else {
                return -1.0;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let aa_decim = enable_aa_decimation != 0;

            if num_layers == 1 {
                return eval_single_genome_ms_ex_with_fine_am(
                    layers[0].0,
                    samp_slice,
                    &ref_feats,
                    layers[0].1,
                    voices_mode,
                    multispeed,
                    brightness,
                    &renderer,
                    aa_decim,
                    false,
                );
            }

            let mut cand_feats = Vec::with_capacity(num_samples);
            let mut dyns = Vec::with_capacity(num_samples);
            if voices_mode == 2 || voices_mode == 3 {
                // Single-SID shared-$D417 evaluation (SameChip2v / SameChip3v):
                // sum filtered voices through one nonlinear chip filter instead of linear Cross-SID mix.
                // Only layers matching the active shared FilterSpec enter vmask (mirrors same_chip.rs:656).
                let mut sf_opt: Option<&FilterSpec> = None;
                for layer in &layers {
                    if let Some(f) = layer.1 {
                        if f.filt_enabled != 0 && (f.filt_voice_mask & 0x07) != 0 {
                            sf_opt = Some(f);
                            break;
                        }
                    }
                }
                let mut vmask = 0u8;
                if let Some(sf) = sf_opt {
                    for (li, layer) in layers.iter().enumerate() {
                        if layer.1 == Some(sf) {
                            vmask |= 1u8 << li;
                        }
                    }
                }
                let exact_sec = autotune::uniform_exact_total_sec(samp_slice, &ref_feats);
                for s in samp_slice {
                    let mut dry_bufs: Vec<Vec<f32>> = Vec::with_capacity(layers.len());
                    let mut max_nf = 1usize;
                    let mut peak = 0.0f32;
                    for &(g, _f_opt, det, _vol) in &layers {
                        // Each layer renders with voices_mode=1 (RingMod/Sync already engages mod_wave internally).
                        let (dry, nf, _t0, ep) = renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                            g,
                            s.midi_pitch,
                            s.gate_sec as f64,
                            s.velocity_dyn as f64,
                            1,
                            false,
                            det,
                            aa_decim,
                            None,
                            exact_sec,
                        );
                        if nf > max_nf {
                            max_nf = nf;
                        }
                        if ep > peak {
                            peak = ep;
                        }
                        dry_bufs.push(dry);
                    }
                    let voice_refs: Vec<(&[f32], f32)> =
                        dry_bufs.iter().map(|b| (b.as_slice(), 1.0f32)).collect();
                    let mixed = renderer.apply_shared_single_sid_filter_ex(
                        &voice_refs,
                        max_nf,
                        sf_opt,
                        vmask,
                        aa_decim,
                        s.midi_pitch,
                    );
                    cand_feats.push(compute_audio_features(
                        &mixed,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        peak,
                    ));
                    dyns.push(s.velocity_dyn);
                }
            } else {
                for s in samp_slice {
                    let (mix, ep_max, raw_peak) =
                        render_cross_sid_mix_with_peak(&layers, s, &renderer, aa_decim);
                    cand_feats.push(compute_audio_features_with_peak(
                        &mix,
                        renderer.sr,
                        s.midi_pitch,
                        Some(s.gate_sec as f64),
                        ep_max,
                        Some(raw_peak),
                        RESID_PATCH_FLAG_IS_REF,
                    ));
                    dyns.push(s.velocity_dyn);
                }
            }
            let extra_gs: Vec<&SidGenome> = layers[1..].iter().map(|l| l.0).collect();
            compute_patch_loss_ms(&ref_feats, &cand_feats, layers[0].0, &dyns, brightness, ms_u8(multispeed))
                + eval_fine_am_ring_penalty(&ref_feats, &cand_feats)
                + compute_extra_layers_pitch_penalty(&ref_feats, &extra_gs)
        }),
    )
}

/// Evaluates current GM Drum loss (`drums.rs` dual-gate loss) for 1-layer (`dry_1v` / `filtered_1v`)
/// or 2/3-layer (`cross_sid_2v`) percussion tiers against `ref_wav`.
/// Returns `-1.0` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_drum_loss_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detunes_cents: *const f32,
    layer_vols: *const u8,
    num_layers: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
) -> f32 {
    ffi_guard(
        -1.0,
        AssertUnwindSafe(|| {
            if sample.is_null() || num_layers == 0 || num_layers > 3 {
                return -1.0;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1.0;
            };
            let samp = &*sample;
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detunes_cents, layer_vols, num_layers)
            else {
                return -1.0;
            };
            eval_drum_cross_sid_loss(
                wav_slice,
                samp,
                &layers,
                sample_rate,
                is_6581 != 0,
                multispeed,
                enable_aa_decimation != 0,
            )
        }),
    )
}

/// Optimizes an instrument `SidGenome` using coarse sweep + multi-restart Simulated Annealing + polish.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genome: *const SidGenome,
    section_filter: *const FilterSpec,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if seed_genome.is_null() || out_best_genome.is_null() {
                return -1;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let seed_g = &*seed_genome;
            let f_opt = if section_filter.is_null() {
                None
            } else {
                Some(&*section_filter)
            };

            let Some(ref_feats) =
                build_ref_feats_from_ptrs(ref_wavs, ref_lens, samp_slice, sample_rate, false)
            else {
                return -1;
            };

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (init_l, best_l, best_g) = optimize_instrument_sa(
                samp_slice,
                &ref_feats,
                seed_g,
                f_opt,
                iterations as usize,
                task_seed,
                voices_mode,
                multispeed,
                brightness,
                &renderer,
            );
            *out_best_genome = best_g;
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

unsafe fn decode_search_options(opts: *const SearchOptions) -> SearchOptions {
    if opts.is_null() {
        return SearchOptions::default();
    }
    let expected_sz = std::mem::size_of::<SearchOptions>();
    let caller_sz = (opts as *const u32).read_unaligned() as usize;
    if caller_sz < 4 {
        return SearchOptions::default();
    }
    // Phase 3a 20-byte SearchOptions had 19 defined bytes + 1 trailing padding byte at offset 19.
    // Clamp copy_len to 19 when caller_sz == 20 so trailing padding cannot clobber enable_aa_decimation.
    let defined_caller_sz = if caller_sz == 20 { 19 } else { caller_sz };
    let copy_len = defined_caller_sz.min(expected_sz);
    let mut base = SearchOptions::default();
    std::ptr::copy_nonoverlapping(
        opts as *const u8,
        &mut base as *mut SearchOptions as *mut u8,
        copy_len,
    );
    base.struct_size = expected_sz as u32;
    base
}

unsafe fn prepare_trimmed_refs<'a>(
    wav_ptrs: &[*const f32],
    lens: &[usize],
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> Option<(Vec<(&'a [f32], f64)>, Vec<AudioFeatures>)> {
    let n = samp_slice.len();
    let mut trimmed_refs: Vec<(&'a [f32], f64)> = Vec::with_capacity(n);
    for i in 0..n {
        let w_raw: &'a [f32] = slice_from_raw_checked(wav_ptrs[i], lens[i])?;
        let (w, effective_gate) = if enable_onset_align {
            let w_trim = trim_preroll_silence(w_raw, sample_rate);
            let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
            let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
            let eff_g = ((samp_slice[i].gate_sec as f64) - trim_sec).max(0.05);
            (w_trim, eff_g)
        } else {
            (w_raw, samp_slice[i].gate_sec as f64)
        };
        trimmed_refs.push((w, effective_gate));
    }

    let mut ref_feats_full: Vec<AudioFeatures> = Vec::with_capacity(n);
    for (i, &(w, eff_g)) in trimmed_refs.iter().enumerate() {
        ref_feats_full.push(compute_audio_features_cached(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            eff_g,
        ));
    }
    Some((trimmed_refs, ref_feats_full))
}

fn prepare_half_rate_refs(
    trimmed_refs: &[(&[f32], f64)],
    samp_slice: &[NoteSample],
    sample_rate: u32,
) -> (u32, Vec<AudioFeatures>) {
    let half_sr = (sample_rate / 2).max(8000);
    let mut ref_feats_half: Vec<AudioFeatures> = Vec::with_capacity(samp_slice.len());
    for (i, &(w_full, eff_g)) in trimmed_refs.iter().enumerate() {
        let w_half = downsample_2x_butterworth(w_full, sample_rate);
        ref_feats_half.push(compute_audio_features(
            &w_half,
            half_sr,
            samp_slice[i].midi_pitch,
            Some(eff_g),
            1.0,
        ));
    }
    (half_sr, ref_feats_half)
}

/// Evaluates and co-tunes per-instrument `preferred_filter` + optional `2v`/`3v` multi-voice
/// variants (including 2-voice Ringmod/Sync `0x15`/`0x55`/`0x13`/`0x53` and 2v/3v detuned ensemble)
/// starting from an already-tuned `dry_winner` genome. Returns `0` on success, `-1` on invalid args.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_instrument_variants_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    dry_winner: *const SidGenome,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_result: *mut InstrumentVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if dry_winner.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let dry_g = &*dry_winner;
            if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                let (half_sr, ref_feats_half) =
                    prepare_half_rate_refs(&trimmed_refs, samp_slice, sample_rate);
                let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                let mut res = refine_instrument_variants_ex(
                    dry_g,
                    samp_slice,
                    &ref_feats_half,
                    multispeed,
                    brightness,
                    &renderer_half,
                    &search_opts,
                );

                // Re-score all winning tiers at FULL sample_rate (48 kHz + 4x AA when enabled)
                // against original 48 kHz reference features.
                let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                let aa_full = search_opts.enable_aa_decimation != 0;
                let rescore = |g: &SidGenome, f_opt: Option<&FilterSpec>, vm: i32| -> f32 {
                    eval_single_genome_ms_ex(
                        g,
                        samp_slice,
                        &ref_feats_full,
                        f_opt,
                        vm,
                        multispeed,
                        brightness,
                        &renderer_full,
                        aa_full,
                        false,
                    )
                };
                let raw_dry_l = rescore(dry_g, None, 1);
                res.dry_1v_loss = if raw_dry_l.is_finite() && raw_dry_l > 0.0 { raw_dry_l } else { f32::INFINITY };
                if res.has_filtered_1v != 0 {
                    res.filtered_1v_loss = rescore(
                        &res.filtered_1v_genome,
                        active_filter_opt(&res.filtered_1v_filter),
                        1,
                    );
                    if !res.filtered_1v_loss.is_finite() || res.filtered_1v_loss <= 0.0 || res.filtered_1v_loss >= res.dry_1v_loss {
                        res.has_filtered_1v = 0;
                        res.filtered_1v_loss = res.dry_1v_loss;
                        res.filtered_1v_genome = *dry_g;
                        res.filtered_1v_filter = FilterSpec::default();
                    }
                } else {
                    res.filtered_1v_loss = res.dry_1v_loss;
                }
                let best_1v_full = res.dry_1v_loss.min(res.filtered_1v_loss);
                if res.has_rm_cand != 0 {
                    res.rm_cand_loss = rescore(&res.rm_cand_genome, active_filter_opt(&res.rm_cand_filter), 1);
                }
                if res.has_2v != 0 {
                    let vm2 = if res.v2_is_ringmod != 0 { 1 } else { 2 };
                    res.v2_loss = rescore(&res.v2_genome, active_filter_opt(&res.v2_filter), vm2);
                    if !res.v2_loss.is_finite() || res.v2_loss <= 0.0 || res.v2_loss >= best_1v_full {
                        res.has_2v = 0;
                        res.v2_loss = best_1v_full;
                    }
                } else {
                    res.v2_loss = best_1v_full;
                }
                let best_2v_full = best_1v_full.min(res.v2_loss);
                if res.has_3v != 0 {
                    res.v3_loss = rescore(&res.v3_genome, active_filter_opt(&res.v3_filter), 3);
                    if !res.v3_loss.is_finite() || res.v3_loss <= 0.0 || res.v3_loss >= best_2v_full {
                        res.has_3v = 0;
                        res.v3_loss = best_2v_full;
                    }
                } else {
                    res.v3_loss = best_2v_full;
                }
                *out_result = res;
            } else {
                let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                *out_result = refine_instrument_variants_ex(
                    dry_g,
                    samp_slice,
                    &ref_feats_full,
                    multispeed,
                    brightness,
                    &renderer,
                    &search_opts,
                );
            }
            0
        }),
    )
}

/// Fast Filtered-1V refinement FFI (runs ONLY Filtered-1V filter-grid screening + Top-2 polish
/// + joint SA at 24 kHz half-rate when enabled, then re-scores at full `sample_rate` with 4x AA).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_filtered_1v_ex(
    base_g1: *const SidGenome,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_filt_genome: *mut SidGenome,
    out_filt_spec: *mut FilterSpec,
    out_filt_loss: *mut f32,
    out_has_filtered: *mut u8,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if base_g1.is_null()
                || out_filt_genome.is_null()
                || out_filt_spec.is_null()
                || out_filt_loss.is_null()
                || out_has_filtered.is_null()
            {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wav_ptrs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_wav_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let dry_g = &*base_g1;
            *out_filt_genome = *dry_g;
            *out_filt_spec = FilterSpec::default();
            *out_filt_loss = f32::INFINITY;
            *out_has_filtered = 0;

            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let (has_f, fg, ff, fl) =
                if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                    let (half_sr, ref_feats_half) =
                        prepare_half_rate_refs(&trimmed_refs, samp_slice, sample_rate);
                    let renderer_half =
                        FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                    let (has_half, best_fg, best_ff, _half_loss) = refine_filtered_1v_ex(
                        dry_g,
                        samp_slice,
                        &ref_feats_half,
                        multispeed,
                        brightness,
                        &renderer_half,
                        &search_opts,
                    );
                    if has_half && best_ff.filt_enabled != 0 {
                        let renderer_full =
                            FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                        let aa_full = search_opts.enable_aa_decimation != 0;
                        let full_loss = eval_single_genome_ms_ex(
                            &best_fg,
                            samp_slice,
                            &ref_feats_full,
                            active_filter_opt(&best_ff),
                            1,
                            multispeed,
                            brightness,
                            &renderer_full,
                            aa_full,
                            false,
                        );
                        (full_loss.is_finite(), best_fg, best_ff, full_loss)
                    } else {
                        (false, *dry_g, FilterSpec::default(), f32::INFINITY)
                    }
                } else {
                    let renderer =
                        FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                    refine_filtered_1v_ex(
                        dry_g,
                        samp_slice,
                        &ref_feats_full,
                        multispeed,
                        brightness,
                        &renderer,
                        &search_opts,
                    )
                };

            if has_f && fl.is_finite() && fl > 0.0 {
                *out_filt_genome = fg;
                *out_filt_spec = ff;
                *out_filt_loss = fl;
                *out_has_filtered = 1;
            }
            0
        }),
    )
}

/// Optimizes `CrossSid4v` (2 SIDs, RingMod/Sync + 1V) and `CrossSid6v` (3 SIDs) melodic tiers.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_cross_sid_mod_variants_ex(
    in_cross: *const CrossSidVariantsResult,
    base_1v_loss: f32,
    rm_2v_genome: *const SidGenome,
    rm_2v_filter: *const FilterSpec,
    rm_2v_loss: f32,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if in_cross.is_null() || rm_2v_genome.is_null() || rm_2v_filter.is_null() || out_res.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wav_ptrs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_wav_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let search_opts = decode_search_options(opts);
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_res = refine_cross_sid_mod_variants_ex(
                &*in_cross,
                base_1v_loss,
                &*rm_2v_genome,
                &*rm_2v_filter,
                rm_2v_loss,
                samp_slice,
                &ref_feats,
                multispeed,
                brightness,
                &renderer,
                &search_opts,
            );
            0
        }),
    )
}

/// Optimizes independent Single-SID `SameChip2v` & `SameChip3v` melodic tiers (#16)
/// with per-Voice `$D417` filter routing on top of a `CrossSidVariantsResult`.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_melodic_same_chip_ex(
    in_cross: *const CrossSidVariantsResult,
    base_1v_loss: f32,
    has_rm_2v: u8,
    rm_2v_genome: *const SidGenome,
    rm_2v_filter: *const FilterSpec,
    rm_2v_loss: f32,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if in_cross.is_null() || out_res.is_null() {
                return -1;
            }
            let rm_seed = if has_rm_2v != 0 && !rm_2v_genome.is_null() && !rm_2v_filter.is_null() {
                Some((&*rm_2v_genome, &*rm_2v_filter, rm_2v_loss))
            } else {
                None
            };
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wav_ptrs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_wav_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let search_opts = decode_search_options(opts);
            let Some((_trimmed, ref_feats)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            *out_res = optimize_melodic_same_chip_ex(
                &*in_cross,
                base_1v_loss,
                samp_slice,
                &ref_feats,
                multispeed,
                brightness,
                &renderer,
                &search_opts,
                rm_seed,
            );
            0
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_cross_sid_variants_with_buckets_ex(
    base_g1: *const SidGenome,
    base_f1: *const FilterSpec,
    ref_wav_ptrs: *const *const f32,
    ref_wav_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    extra_1v_genomes: *const SidGenome,
    extra_1v_filters: *const FilterSpec,
    extra_1v_count: usize,
    extra_multi_hits: *const autotune::DiscoverMultiHit,
    extra_multi_count: usize,
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if base_g1.is_null() || out_res.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wav_ptrs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_wav_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            if extra_1v_count > 4096 || extra_multi_count > 4096 {
                return -1;
            }
            if extra_1v_count > 0 && (extra_1v_genomes.is_null() || extra_1v_filters.is_null()) {
                return -1;
            }
            if extra_multi_count > 0 && extra_multi_hits.is_null() {
                return -1;
            }
            let mut extra_1v = Vec::new();
            if extra_1v_count > 0 {
                let gs = std::slice::from_raw_parts(extra_1v_genomes, extra_1v_count);
                let fs = std::slice::from_raw_parts(extra_1v_filters, extra_1v_count);
                extra_1v.reserve(extra_1v_count);
                for i in 0..extra_1v_count {
                    extra_1v.push((gs[i], fs[i]));
                }
            }
            let mut extra_2v = Vec::new();
            let mut extra_3v = Vec::new();
            if extra_multi_count > 0 {
                let ms = std::slice::from_raw_parts(extra_multi_hits, extra_multi_count);
                for m in ms {
                    if m.voices == 2 {
                        extra_2v.push((m.g1, m.f1, m.g2, m.f2, m.vol2));
                    } else if m.voices == 3 {
                        extra_3v.push((m.g1, m.f1, m.g2, m.f2, m.g3, m.f3, m.vol2, m.vol3));
                    }
                }
            }
            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let f1 = if base_f1.is_null() {
                FilterSpec::default()
            } else {
                *base_f1
            };
            if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                let (half_sr, ref_feats_half) =
                    prepare_half_rate_refs(&trimmed_refs, samp_slice, sample_rate);
                let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                let mut res = refine_cross_sid_variants_with_buckets_ex(
                    &*base_g1,
                    &f1,
                    samp_slice,
                    &ref_feats_half,
                    multispeed,
                    brightness,
                    &renderer_half,
                    &search_opts,
                    &extra_1v,
                    &extra_2v,
                    &extra_3v,
                );

                // Re-score Cross-2V and Cross-3V winners at FULL sample_rate against original 48 kHz features
                // with a fast 1-shot 48 kHz layer-volume sweep so 24kHz->48kHz AA balance shifts don't
                // cause false rejections.
                let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                let aa_full = search_opts.enable_aa_decimation != 0;
                let use_par_full = should_use_rayon(search_opts.max_inner_threads);
                let base_1v_full = eval_single_genome_ms_ex_with_fine_am(
                    &*base_g1,
                    samp_slice,
                    &ref_feats_full,
                    active_filter_opt(&f1),
                    1,
                    multispeed,
                    brightness,
                    &renderer_full,
                    aa_full,
                    false,
                );
                if res.has_cross_2v != 0 {
                    let cur_v1 = res.cross_2v_layer_vol[1].clamp(1, 15);
                    let mut cand_v1s = Vec::with_capacity(5);
                    for v in [
                        cur_v1,
                        (cur_v1 as i32 - 3).clamp(1, 15) as u8,
                        (cur_v1 as i32 + 3).clamp(1, 15) as u8,
                        15u8,
                        8u8,
                    ] {
                        if !cand_v1s.contains(&v) {
                            cand_v1s.push(v);
                        }
                    }
                    let tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> =
                        cand_v1s
                            .iter()
                            .map(|&v1| {
                                (
                                    vec![
                                        (
                                            &res.cross_2v_genomes[0],
                                            active_filter_opt(&res.cross_2v_filters[0]),
                                            res.cross_2v_detune_cents[0],
                                            res.cross_2v_layer_vol[0],
                                        ),
                                        (
                                            &res.cross_2v_genomes[1],
                                            active_filter_opt(&res.cross_2v_filters[1]),
                                            res.cross_2v_detune_cents[1],
                                            v1,
                                        ),
                                    ],
                                    1,
                                )
                            })
                            .collect();
                    let losses2 = eval_cross_sid_tiers_batch_ms_ex(
                        &tier_specs,
                        samp_slice,
                        &ref_feats_full,
                        multispeed,
                        brightness,
                        &renderer_full,
                        aa_full,
                        use_par_full,
                    );
                    let mut best_l2 = f32::INFINITY;
                    let mut best_v1 = cur_v1;
                    for (&v1, l) in cand_v1s.iter().zip(losses2.into_iter()) {
                        if l.is_finite() && l > 0.0 && l < best_l2 {
                            best_l2 = l;
                            best_v1 = v1;
                        }
                    }
                    res.cross_2v_loss = best_l2;
                    res.cross_2v_layer_vol[1] = best_v1;
                    if res.cross_2v_loss >= base_1v_full {
                        res.has_cross_2v = 0;
                        res.cross_2v_loss = base_1v_full;
                    }
                } else {
                    res.cross_2v_loss = base_1v_full;
                }
                let best_pre3_full = base_1v_full.min(res.cross_2v_loss);
                if res.has_cross_3v != 0 {
                    let cur_v1 = res.cross_3v_layer_vol[1].clamp(1, 15);
                    let cur_v2 = res.cross_3v_layer_vol[2].clamp(1, 15);
                    let mut vol_pairs: Vec<(u8, u8)> = Vec::with_capacity(9);
                    for v2 in [
                        cur_v2,
                        (cur_v2 as i32 - 3).clamp(1, 15) as u8,
                        (cur_v2 as i32 + 3).clamp(1, 15) as u8,
                        15u8,
                        8u8,
                    ] {
                        if !vol_pairs.contains(&(cur_v1, v2)) {
                            vol_pairs.push((cur_v1, v2));
                        }
                    }
                    for v1 in [
                        (cur_v1 as i32 - 3).clamp(1, 15) as u8,
                        (cur_v1 as i32 + 3).clamp(1, 15) as u8,
                        15u8,
                        8u8,
                    ] {
                        if !vol_pairs.contains(&(v1, cur_v2)) {
                            vol_pairs.push((v1, cur_v2));
                        }
                    }
                    let tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> =
                        vol_pairs
                            .iter()
                            .map(|&(v1, v2)| {
                                (
                                    vec![
                                        (
                                            &res.cross_3v_genomes[0],
                                            active_filter_opt(&res.cross_3v_filters[0]),
                                            res.cross_3v_detune_cents[0],
                                            res.cross_3v_layer_vol[0],
                                        ),
                                        (
                                            &res.cross_3v_genomes[1],
                                            active_filter_opt(&res.cross_3v_filters[1]),
                                            res.cross_3v_detune_cents[1],
                                            v1,
                                        ),
                                        (
                                            &res.cross_3v_genomes[2],
                                            active_filter_opt(&res.cross_3v_filters[2]),
                                            res.cross_3v_detune_cents[2],
                                            v2,
                                        ),
                                    ],
                                    1,
                                )
                            })
                            .collect();
                    let losses3 = eval_cross_sid_tiers_batch_ms_ex(
                        &tier_specs,
                        samp_slice,
                        &ref_feats_full,
                        multispeed,
                        brightness,
                        &renderer_full,
                        aa_full,
                        use_par_full,
                    );
                    let mut best_l3 = f32::INFINITY;
                    let mut best_vp = (cur_v1, cur_v2);
                    for (&vp, l) in vol_pairs.iter().zip(losses3.into_iter()) {
                        if l.is_finite() && l > 0.0 && l < best_l3 {
                            best_l3 = l;
                            best_vp = vp;
                        }
                    }
                    res.cross_3v_loss = best_l3;
                    res.cross_3v_layer_vol[1] = best_vp.0;
                    res.cross_3v_layer_vol[2] = best_vp.1;
                    if res.cross_3v_loss >= best_pre3_full {
                        res.has_cross_3v = 0;
                        res.cross_3v_loss = best_pre3_full;
                    }
                } else {
                    res.cross_3v_loss = best_pre3_full;
                }
                *out_res = res;
            } else {
                let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                *out_res = refine_cross_sid_variants_with_buckets_ex(
                    &*base_g1,
                    &f1,
                    samp_slice,
                    &ref_feats_full,
                    multispeed,
                    brightness,
                    &renderer,
                    &search_opts,
                    &extra_1v,
                    &extra_2v,
                    &extra_3v,
                );
            }
            0
        }),
    )
}

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) using the exact same
/// single-chip `synthesize_prefilter_dry_detuned_ex` + `apply_filter_to_dry_ex` + hardware-exact
/// `$D418` 4-bit volume (`1..=15`) weighted sum path as the Cross-SID optimizer.
/// `detune_cents` may be null for `0.0` default per layer; `layer_vol` may be null for `15` default.
/// If `out_buf` is null or `out_len == 0`, returns required length.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_cross_sid_note(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detune_cents: *const f32,
    layer_vol: *const u8,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return 0;
            }
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detune_cents, layer_vol, num_layers)
            else {
                return 0;
            };
            let sample = NoteSample {
                midi_pitch,
                gate_sec,
                velocity_dyn,
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, _) =
                render_cross_sid_mix(&layers, &sample, &renderer, enable_aa_decimation != 0);
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) over an exact total duration
/// (`total_sec > 0.0`, else default `gate_sec + 0.45`) into mono `f32` PCM for 1:1 SF2/SID alignment.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_cross_sid_note_exact(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detune_cents: *const f32,
    layer_vol: *const u8,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    velocity_dyn: f32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return 0;
            }
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detune_cents, layer_vol, num_layers)
            else {
                return 0;
            };
            let sample = NoteSample {
                midi_pitch,
                gate_sec,
                velocity_dyn,
            };
            let exact_sec = if total_sec.is_finite() && total_sec > 0.0 {
                Some((total_sec as f64).min(4.0))
            } else {
                None
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, _) = render_cross_sid_mix_exact(
                &layers,
                &sample,
                &renderer,
                enable_aa_decimation != 0,
                exact_sec,
            );
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Renders a Cross-SID multi-layer note (`num_layers` in `1..=3`) into interleaved stereo `f32`
/// (`L0, R0, L1, R1, ...`), applying `$D418` 4-bit volume (`1..=15`) and symmetric sustain-aware panning.
/// `detune_cents` may be null for `0.0` default per layer; `layer_vol` may be null for `15` default.
/// If `out_buf` is null or `out_len == 0`, returns required `f32` element count (`2 * frames`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_cross_sid_note_stereo(
    genomes: *const SidGenome,
    filters: *const FilterSpec,
    detune_cents: *const f32,
    layer_vol: *const u8,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    velocity_dyn: f32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if num_layers == 0 || num_layers > 3 {
                return 0;
            }
            let Some(layers) =
                collect_layer_tuples(genomes, filters, detune_cents, layer_vol, num_layers)
            else {
                return 0;
            };
            let sample = NoteSample {
                midi_pitch,
                gate_sec,
                velocity_dyn,
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let (wav, _) =
                render_cross_sid_mix_stereo(&layers, &sample, &renderer, enable_aa_decimation != 0);
            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Renders a stateful polyphonic / multi-channel sequence across up to 3 persistent reSID-fp
/// SID chips into interleaved stereo `f32` (`L0, R0, L1, R1, ...`), returning frames written
/// (or required stereo frame count if `out_interleaved_stereo` is null or `out_frames == 0`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sidfont_sequence_stereo(
    tiers: *const SidSequenceTier,
    n_tiers: usize,
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
    notes: *const SidSequenceNote,
    n_notes: usize,
    total_sec: f32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    sample_rate: u32,
    out_interleaved_stereo: *mut f32,
    out_frames: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(t_slice) = slice_from_raw_checked(tiers, n_tiers) else {
                return 0;
            };
            let Some(layer_specs) = collect_sequence_layer_specs(
                layer_genomes,
                layer_filters,
                layer_detune_cents,
                layer_vols,
                n_layers,
            ) else {
                return 0;
            };
            let total_sec = if total_sec.is_finite() {
                total_sec.clamp(0.05, 600.0)
            } else {
                0.05
            };
            let sr = sample_rate.max(8000);
            let req_frames = ((total_sec as f64) * (sr as f64)).round().max(1.0) as usize;
            if out_interleaved_stereo.is_null() || out_frames == 0 {
                return req_frames;
            }

            let n_slice: &[SidSequenceNote] =
                slice_from_raw_checked(notes, n_notes).unwrap_or(&[]);

            let wav = render_sidfont_sequence_stereo(
                t_slice,
                &layer_specs,
                n_slice,
                total_sec,
                is_6581 != 0,
                multispeed,
                enable_aa_decimation != 0,
                sr,
            );
            let frames_avail = wav.len() / 2;
            let copy_frames = frames_avail.min(out_frames);
            let copy_floats = copy_frames * 2;
            if copy_floats > 0 {
                let Some(dst) =
                    slice_from_raw_mut_checked(out_interleaved_stereo, copy_floats)
                else {
                    return 0;
                };
                dst.copy_from_slice(&wav[..copy_floats]);
            }
            copy_frames
        }),
    )
}

/// Renders a SidFont sequence with true per-voice oscilloscope buffers (`3 * num_chips`) and plays it directly.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_and_play_sidfont_sequence(
    tiers: *const SidSequenceTier,
    n_tiers: usize,
    layer_genomes: *const SidGenome,
    layer_filters: *const FilterSpec,
    layer_detune_cents: *const f32,
    layer_vols: *const u8,
    n_layers: usize,
    notes: *const SidSequenceNote,
    n_notes: usize,
    total_sec: f32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    sample_rate: u32,
    vice_stereo_mode: u8,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(t_slice) = slice_from_raw_checked(tiers, n_tiers) else {
                stop_audio();
                return 0;
            };
            let Some(layer_specs) = collect_sequence_layer_specs(
                layer_genomes,
                layer_filters,
                layer_detune_cents,
                layer_vols,
                n_layers,
            ) else {
                stop_audio();
                return 0;
            };
            let total_sec = if total_sec.is_finite() {
                total_sec.clamp(0.05, 600.0)
            } else {
                0.05
            };
            let sr = sample_rate.max(8000);
            let n_slice: &[SidSequenceNote] =
                slice_from_raw_checked(notes, n_notes).unwrap_or(&[]);

            let (mut wav, voice_bufs) = crate::sid_model::render_sidfont_sequence_stereo_with_voices(
                t_slice,
                &layer_specs,
                n_slice,
                total_sec,
                is_6581 != 0,
                multispeed,
                enable_aa_decimation != 0,
                sr,
            );
            if vice_stereo_mode == 0 {
                for ch in wav.chunks_exact_mut(2) {
                    let m = 0.5 * (ch[0] + ch[1]);
                    ch[0] = m;
                    ch[1] = m;
                }
            } else if vice_stereo_mode == 2 {
                for ch in wav.chunks_exact_mut(2) {
                    let l = ch[0];
                    let r = ch[1];
                    ch[0] = (0.85 * l + 0.25 * r).clamp(-1.0, 1.0);
                    ch[1] = (0.85 * r + 0.25 * l).clamp(-1.0, 1.0);
                }
            }
            audio_player::set_vice_stereo_mode(vice_stereo_mode);
            let frames = audio_player::load_pcm_buffer_with_voices(wav, voice_bufs, sr);
            let _ = play_audio();
            frames
        }),
    )
}

/// Extended version of `chipforge_optimize_instrument` accepting `SearchOptions` (null => defaults).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genome: *const SidGenome,
    section_filter: *const FilterSpec,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
    opts: *const SearchOptions,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if seed_genome.is_null() || out_best_genome.is_null() {
                return -1;
            }
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let seed_g = &*seed_genome;
            let f_opt = if section_filter.is_null() {
                None
            } else {
                Some(&*section_filter)
            };

            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let (init_l, best_l, best_g) =
                if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                    let (half_sr, ref_feats_half) =
                        prepare_half_rate_refs(&trimmed_refs, samp_slice, sample_rate);
                    let aa_decim = search_opts.enable_aa_decimation != 0;

                    let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                    let renderer_full =
                        FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);

                    let init_loss_full = eval_single_genome_ex(
                        seed_g,
                        samp_slice,
                        &ref_feats_full,
                        f_opt,
                        voices_mode,
                        brightness,
                        &renderer_full,
                        aa_decim,
                    );

                    let (_init_half, _best_half, _best_g_half, top_cands) =
                        optimize_instrument_sa_top_k(
                            samp_slice,
                            &ref_feats_half,
                            seed_g,
                            f_opt,
                            iterations as usize,
                            task_seed,
                            voices_mode,
                            multispeed,
                            brightness,
                            &renderer_half,
                            &search_opts,
                            6,
                        );

                    let eval_top = |(idx, &cand): (usize, &SidGenome)| {
                        let l = eval_single_genome_ex(
                            &cand,
                            samp_slice,
                            &ref_feats_full,
                            f_opt,
                            voices_mode,
                            brightness,
                            &renderer_full,
                            aa_decim,
                        );
                        (l, idx, cand)
                    };
                    let scored_full: Vec<(f32, usize, SidGenome)> =
                        if crate::autotune::should_use_rayon(search_opts.max_inner_threads) {
                            top_cands.par_iter().enumerate().map(eval_top).collect()
                        } else {
                            top_cands.iter().enumerate().map(eval_top).collect()
                        };

                    let mut best_full_loss = if init_loss_full.is_finite() && init_loss_full > 0.0 { init_loss_full } else { f32::INFINITY };
                    let mut best_full_genome = *seed_g;
                    for (l, _idx, cand) in scored_full {
                        if l.is_finite() && l > 0.0 && l < best_full_loss {
                            best_full_loss = l;
                            best_full_genome = cand;
                        }
                    }

                    let (polished_l, polished_g) = focused_48k_coord_polish(
                        best_full_genome,
                        best_full_loss,
                        samp_slice,
                        &ref_feats_full,
                        f_opt,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_full,
                        &search_opts,
                    );
                    (init_loss_full, polished_l, polished_g)
                } else {
                    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                    optimize_instrument_sa_ex(
                        samp_slice,
                        &ref_feats_full,
                        seed_g,
                        f_opt,
                        iterations as usize,
                        task_seed,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer,
                        &search_opts,
                    )
                };
            *out_best_genome = best_g;
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

/// Unified multi-seed + optional Compact-2 / Compact-4 optimizing entry point.
/// Evaluates `seed_genomes[0..num_seeds.min(8)]` in a single search pass and optionally outputs
/// 1-shot All-Axis polished `compact2` (`wt_len <= 2`) and `compact4` (`wt_len <= 4`) genomes.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument_multi_seed_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genomes: *const SidGenome,
    num_seeds: usize,
    section_filter: *const FilterSpec,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
    out_compact2_genome: *mut SidGenome,
    out_compact2_loss: *mut f32,
    out_compact4_genome: *mut SidGenome,
    out_compact4_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if seed_genomes.is_null() || num_seeds == 0 || out_best_genome.is_null() {
                return -1;
            }
            let Some(raw_seeds) = slice_from_raw_checked(seed_genomes, num_seeds.min(8)) else {
                return -1;
            };
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let f_opt = if section_filter.is_null() {
                None
            } else {
                Some(&*section_filter)
            };

            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let want_compact = !out_compact2_genome.is_null()
                || !out_compact2_loss.is_null()
                || !out_compact4_genome.is_null()
                || !out_compact4_loss.is_null();

            let (init_l, best_l, best_g, compact2_opt, compact4_opt) =
                if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                    let (half_sr, ref_feats_half) =
                        prepare_half_rate_refs(&trimmed_refs, samp_slice, sample_rate);
                    let aa_decim = search_opts.enable_aa_decimation != 0;
                    let use_par = should_use_rayon(search_opts.max_inner_threads);

                    let renderer_half =
                        FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                    let renderer_full =
                        FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);

                    let eval_full_ms = |g: &SidGenome| -> f32 {
                        eval_single_genome_ms_ex(
                            g,
                            samp_slice,
                            &ref_feats_full,
                            f_opt,
                            voices_mode,
                            multispeed,
                            brightness,
                            &renderer_full,
                            aa_decim,
                            false,
                        )
                    };

                    let mut init_best_g = raw_seeds[0];
                    let mut init_loss_full = f32::INFINITY;
                    let init_scores: Vec<f32> = if use_par && raw_seeds.len() > 1 {
                        raw_seeds.par_iter().map(eval_full_ms).collect()
                    } else {
                        raw_seeds.iter().map(eval_full_ms).collect()
                    };
                    for (&sg, sl) in raw_seeds.iter().zip(init_scores) {
                        if sl.is_finite() && sl > 0.0 && sl < init_loss_full {
                            init_loss_full = sl;
                            init_best_g = sg;
                        }
                    }

                    let half_out = optimize_instrument_sa_multi_seed_ex(
                        samp_slice,
                        &ref_feats_half,
                        raw_seeds,
                        f_opt,
                        iterations as usize,
                        task_seed,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_half,
                        &search_opts,
                        6,
                        want_compact,
                    );

                    let top_scores: Vec<f32> = if use_par && half_out.top_k.len() > 1 {
                        half_out.top_k.par_iter().map(eval_full_ms).collect()
                    } else {
                        half_out.top_k.iter().map(eval_full_ms).collect()
                    };
                    let mut best_full_loss = if init_loss_full.is_finite() && init_loss_full > 0.0 { init_loss_full } else { f32::INFINITY };
                    let mut best_full_genome = init_best_g;
                    for (&cand, l) in half_out.top_k.iter().zip(top_scores) {
                        if l.is_finite() && l > 0.0 && l < best_full_loss {
                            best_full_loss = l;
                            best_full_genome = cand;
                        }
                    }
                    let (polished_l, polished_g) = focused_48k_coord_polish(
                        best_full_genome,
                        best_full_loss,
                        samp_slice,
                        &ref_feats_full,
                        f_opt,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_full,
                        &search_opts,
                    );

                    let mut c2_full = if want_compact {
                        half_out.compact2.map(|(_, g2)| {
                            let l2 = eval_full_ms(&g2);
                            if search_opts.enable_coord_polish != 0 && g2 != polished_g {
                                focused_48k_coord_polish(
                                    g2,
                                    l2,
                                    samp_slice,
                                    &ref_feats_full,
                                    f_opt,
                                    voices_mode,
                                    multispeed,
                                    brightness,
                                    &renderer_full,
                                    &search_opts,
                                )
                            } else {
                                (l2, g2)
                            }
                        })
                    } else {
                        None
                    };
                    let mut c4_full = if want_compact {
                        half_out.compact4.map(|(_, g4)| {
                            let l4 = eval_full_ms(&g4);
                            if search_opts.enable_coord_polish != 0 && g4 != polished_g {
                                focused_48k_coord_polish(
                                    g4,
                                    l4,
                                    samp_slice,
                                    &ref_feats_full,
                                    f_opt,
                                    voices_mode,
                                    multispeed,
                                    brightness,
                                    &renderer_full,
                                    &search_opts,
                                )
                            } else {
                                (l4, g4)
                            }
                        })
                    } else {
                        None
                    };
                    if want_compact {
                        if (polished_g.wt_len as usize) <= 2
                            && c2_full.map_or(true, |(l2, _)| polished_l <= l2)
                        {
                            c2_full = Some((polished_l, polished_g));
                        }
                        if let Some((l2, g2)) = c2_full {
                            if c4_full.map_or(true, |(l4, _)| l2 <= l4) {
                                c4_full = Some((l2, g2));
                            }
                        }
                        if (polished_g.wt_len as usize) <= 4
                            && c4_full.map_or(true, |(l4, _)| polished_l <= l4)
                        {
                            c4_full = Some((polished_l, polished_g));
                        }
                    }
                    (init_loss_full, polished_l, polished_g, c2_full, c4_full)
                } else {
                    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                    let out = optimize_instrument_sa_multi_seed_ex(
                        samp_slice,
                        &ref_feats_full,
                        raw_seeds,
                        f_opt,
                        iterations as usize,
                        task_seed,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer,
                        &search_opts,
                        1,
                        want_compact,
                    );
                    (out.init_loss, out.best_loss, out.best_genome, out.compact2, out.compact4)
                };

            *out_best_genome = best_g;
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            let (c2_l, c2_g) = compact2_opt.unwrap_or((best_l, best_g));
            if !out_compact2_genome.is_null() {
                *out_compact2_genome = c2_g;
            }
            if !out_compact2_loss.is_null() {
                *out_compact2_loss = c2_l;
            }
            let (c4_l, c4_g) = compact4_opt.unwrap_or((best_l, best_g));
            if !out_compact4_genome.is_null() {
                *out_compact4_genome = c4_g;
            }
            if !out_compact4_loss.is_null() {
                *out_compact4_loss = c4_l;
            }
            0
        }),
    )
}

/// Heterogeneous `(SidGenome, FilterSpec)` multi-seed SA funnel optimization entry point.
/// Evaluates `seed_genomes[0..num_seeds]` paired with `seed_filters[0..num_seeds]` in a single
/// lockstep SA funnel and polishes the winning pair against its winning `FilterSpec`.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_instrument_multi_seed_pairs_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genomes: *const SidGenome,
    seed_filters: *const FilterSpec,
    num_seeds: usize,
    iterations: u32,
    task_seed: u64,
    voices_mode: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_best_genome: *mut SidGenome,
    out_best_filter: *mut FilterSpec,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_seeds == 0
                || num_seeds > 64
                || num_samples == 0
                || num_samples > 64
                || sample_rate == 0
                || !brightness.is_finite()
                || out_best_genome.is_null()
                || out_best_filter.is_null()
                || (out_best_genome as usize) % std::mem::align_of::<SidGenome>() != 0
                || (out_best_filter as usize) % std::mem::align_of::<FilterSpec>() != 0
            {
                return -1;
            }
            if !out_best_loss.is_null()
                && (out_best_loss as usize) % std::mem::align_of::<f32>() != 0
            {
                return -1;
            }
            let Some(gen_slice) = slice_from_raw_checked(seed_genomes, num_seeds) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(seed_filters, num_seeds) else {
                return -1;
            };
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };

            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };

            let mut pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(num_seeds);
            for i in 0..num_seeds {
                let f = if filt_slice[i].filt_enabled != 0 {
                    filt_slice[i]
                } else {
                    FilterSpec::default()
                };
                pairs.push((gen_slice[i], f));
            }

            let (best_g, best_f, best_l) =
                if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
                    let (half_sr, ref_feats_half) =
                        prepare_half_rate_refs(&trimmed_refs, samp_slice, sample_rate);
                    let aa_decim = search_opts.enable_aa_decimation != 0;
                    let use_par = should_use_rayon(search_opts.max_inner_threads);

                    let renderer_half =
                        FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
                    let renderer_full =
                        FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);

                    let init_scores = eval_genome_filter_pairs_ms_ex(
                        &pairs,
                        samp_slice,
                        &ref_feats_full,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_full,
                        aa_decim,
                        use_par,
                        false,
                    );
                    let mut best_full_g = pairs[0].0;
                    let mut best_full_f = pairs[0].1;
                    let mut best_full_l = f32::INFINITY;
                    for (&(sg, sf), &sl) in pairs.iter().zip(init_scores.iter()) {
                        if sl.is_finite() && sl < best_full_l {
                            best_full_l = sl;
                            best_full_g = sg;
                            best_full_f = sf;
                        }
                    }

                    let (half_g, half_f, _half_l) = optimize_instrument_multi_seed_pairs_ex(
                        &pairs,
                        samp_slice,
                        &ref_feats_half,
                        iterations as usize,
                        task_seed,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_half,
                        &search_opts,
                    );
                    let half_full_l = eval_single_genome_ms_ex(
                        &half_g,
                        samp_slice,
                        &ref_feats_full,
                        active_filter_opt(&half_f),
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer_full,
                        aa_decim,
                        false,
                    );
                    if half_full_l.is_finite() && half_full_l < best_full_l {
                        best_full_l = half_full_l;
                        best_full_g = half_g;
                        best_full_f = half_f;
                    }

                    if search_opts.enable_coord_polish != 0 {
                        let (polished_l, polished_g) = coordinate_descent_polish_ex(
                            best_full_g,
                            best_full_l,
                            samp_slice,
                            &ref_feats_full,
                            active_filter_opt(&best_full_f),
                            voices_mode,
                            multispeed,
                            brightness,
                            &renderer_full,
                            &search_opts,
                            aa_decim,
                        );
                        (polished_g, best_full_f, polished_l)
                    } else {
                        (best_full_g, best_full_f, best_full_l)
                    }
                } else {
                    let renderer =
                        FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
                    optimize_instrument_multi_seed_pairs_ex(
                        &pairs,
                        samp_slice,
                        &ref_feats_full,
                        iterations as usize,
                        task_seed,
                        voices_mode,
                        multispeed,
                        brightness,
                        &renderer,
                        &search_opts,
                    )
                };

            *out_best_genome = best_g;
            *out_best_filter = if best_f.filt_enabled != 0 {
                best_f
            } else {
                FilterSpec::default()
            };
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_polish_ringmod_seeds_ex(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    seed_genomes: *const SidGenome,
    seed_filters: *const FilterSpec,
    num_seeds: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    opts: *const SearchOptions,
    out_best_genome: *mut SidGenome,
    out_best_filter: *mut FilterSpec,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_seeds == 0
                || num_seeds > 64
                || num_samples == 0
                || num_samples > 64
                || sample_rate == 0
                || !brightness.is_finite()
                || out_best_genome.is_null()
                || out_best_filter.is_null()
                || (out_best_genome as usize) % std::mem::align_of::<SidGenome>() != 0
                || (out_best_filter as usize) % std::mem::align_of::<FilterSpec>() != 0
            {
                return -1;
            }
            if !out_best_loss.is_null()
                && (out_best_loss as usize) % std::mem::align_of::<f32>() != 0
            {
                return -1;
            }
            let Some(gen_slice) = slice_from_raw_checked(seed_genomes, num_seeds) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(seed_filters, num_seeds) else {
                return -1;
            };
            let Some(wav_ptrs) = slice_from_raw_checked(ref_wavs, num_samples) else {
                return -1;
            };
            let Some(lens) = slice_from_raw_checked(ref_lens, num_samples) else {
                return -1;
            };
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };

            let search_opts = decode_search_options(opts);
            let Some((trimmed_refs, ref_feats_full)) = prepare_trimmed_refs(
                wav_ptrs,
                lens,
                samp_slice,
                sample_rate,
                search_opts.enable_onset_align != 0,
            ) else {
                return -1;
            };
            let _ = &trimmed_refs;

            let mut pairs: Vec<(SidGenome, FilterSpec)> = Vec::with_capacity(num_seeds);
            for i in 0..num_seeds {
                let f = if filt_slice[i].filt_enabled != 0 {
                    filt_slice[i]
                } else {
                    FilterSpec::default()
                };
                pairs.push((gen_slice[i], f));
            }

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            if let Some((best_g, best_f, best_l)) = autotune::polish_ringmod_seeds_ex(
                &pairs,
                samp_slice,
                &ref_feats_full,
                multispeed,
                brightness,
                &renderer,
                &search_opts,
            ) {
                *out_best_genome = best_g;
                *out_best_filter = if best_f.filt_enabled != 0 {
                    best_f
                } else {
                    FilterSpec::default()
                };
                if !out_best_loss.is_null() {
                    *out_best_loss = best_l;
                }
            } else {
                *out_best_genome = pairs[0].0;
                *out_best_filter = FilterSpec::default();
                if !out_best_loss.is_null() {
                    *out_best_loss = f32::INFINITY;
                }
            }
            0
        }),
    )
}

/// Evaluates `N` (`num_tiers`) single- or multi-layer `(SidGenome, FilterSpec, detune_cents, layer_vol)`
/// tiers against `M` (`num_targets`) target `(ref_wavs, samples)` sets in one FFI call using
/// GPU-native scalar loss batching for 1-layer 1V tiers and Rayon parallelism for multi-layer/ensemble tiers.
/// Output `out_losses` has row-major length `num_tiers * num_targets` (`out_losses[tier * num_targets + target]`),
/// with `-1.0` marking any invalid tier/target entry. Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_cross_matrix_batch_ex(
    target_ref_wavs: *const *const f32,
    target_ref_lens: *const usize,
    target_samples: *const NoteSample,
    target_num_samples: *const usize,
    target_brightness: *const f32,
    num_targets: usize,
    tier_layer_counts: *const u8,
    tier_genomes: *const SidGenome,
    tier_filters: *const FilterSpec,
    tier_detunes_cents: *const f32,
    tier_layer_vols: *const u8,
    tier_voices_modes: *const i32,
    num_tiers: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_aa_decimation: u8,
    enable_onset_align: u8,
    out_losses: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_targets == 0 || num_tiers == 0 {
                return -1;
            }
            let Some(t_counts) = slice_from_raw_checked(target_num_samples, num_targets) else {
                return -1;
            };
            let total_target_samples: usize = match t_counts.iter().try_fold(0usize, |acc, &c| acc.checked_add(c)) {
                Some(tot) if tot > 0 => tot,
                _ => return -1,
            };
            let Some(all_wav_ptrs) = slice_from_raw_checked(target_ref_wavs, total_target_samples) else {
                return -1;
            };
            let Some(all_lens) = slice_from_raw_checked(target_ref_lens, total_target_samples) else {
                return -1;
            };
            let Some(all_samples) = slice_from_raw_checked(target_samples, total_target_samples) else {
                return -1;
            };
            let bright_slice = slice_from_raw_checked(target_brightness, num_targets);

            let Some(l_counts) = slice_from_raw_checked(tier_layer_counts, num_tiers) else {
                return -1;
            };
            let tier_slots = match num_tiers.checked_mul(3) {
                Some(s) => s,
                None => return -1,
            };
            let Some(t_genomes) = slice_from_raw_checked(tier_genomes, tier_slots) else {
                return -1;
            };
            let t_filters = slice_from_raw_checked(tier_filters, tier_slots);
            let t_detunes = slice_from_raw_checked(tier_detunes_cents, tier_slots);
            let t_vols = slice_from_raw_checked(tier_layer_vols, tier_slots);
            let t_vms = slice_from_raw_checked(tier_voices_modes, num_tiers);

            let out_len = match num_tiers.checked_mul(num_targets) {
                Some(l) => l,
                None => return -1,
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_losses, out_len) else {
                return -1;
            };
            out_slice.fill(-1.0);

            let mut target_slices: Vec<Option<(&[NoteSample], Vec<&[f32]>, f32)>> =
                Vec::with_capacity(num_targets);
            let mut offset = 0usize;
            for (m_idx, &cnt) in t_counts.iter().enumerate() {
                if cnt == 0 {
                    target_slices.push(None);
                    continue;
                }
                let samp_sub = &all_samples[offset..offset + cnt];
                let wav_sub = &all_wav_ptrs[offset..offset + cnt];
                let len_sub = &all_lens[offset..offset + cnt];
                offset += cnt;
                let b_val = bright_slice.map_or(0.25, |bs| bs[m_idx]);
                let mut raw_wavs = Vec::with_capacity(cnt);
                let mut valid = true;
                for i in 0..cnt {
                    if let Some(ws) = slice_from_raw_checked(wav_sub[i], len_sub[i]) {
                        raw_wavs.push(ws);
                    } else {
                        valid = false;
                        break;
                    }
                }
                if valid {
                    target_slices.push(Some((samp_sub, raw_wavs, b_val)));
                } else {
                    target_slices.push(None);
                }
            }

            let align = enable_onset_align != 0;
            let prepared_targets: Vec<Option<(&[NoteSample], Vec<AudioFeatures>, f32)>> =
                target_slices
                    .into_par_iter()
                    .map(|opt| {
                        let (samp_sub, raw_wavs, b_val) = opt?;
                        let mut rf = Vec::with_capacity(samp_sub.len());
                        for (i, w_raw) in raw_wavs.into_iter().enumerate() {
                            let (w, eff_g) = if align {
                                let w_trim = trim_preroll_silence(w_raw, sample_rate);
                                let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
                                let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
                                let eff_g = ((samp_sub[i].gate_sec as f64) - trim_sec).max(0.05);
                                (w_trim, eff_g)
                            } else {
                                (w_raw, samp_sub[i].gate_sec as f64)
                            };
                            rf.push(compute_audio_features_cached(
                                w,
                                sample_rate,
                                samp_sub[i].midi_pitch,
                                eff_g,
                            ));
                        }
                        Some((samp_sub, rf, b_val))
                    })
                    .collect();

            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let aa_decim = enable_aa_decimation != 0;
            let use_par = autotune::use_rayon_parallel();

            let all_tier_specs: Vec<(Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)>, i32)> =
                (0..num_tiers)
                    .map(|n_idx| {
                        let lc = l_counts[n_idx] as usize;
                        if lc == 0 || lc > 3 {
                            return (Vec::new(), 1);
                        }
                        let base = n_idx * 3;
                        let vm = t_vms.map_or(1, |v| v[n_idx]);
                        let mut layers = Vec::with_capacity(lc);
                        for k in 0..lc {
                            let idx = base + k;
                            let f_opt =
                                t_filters.map(|fs| &fs[idx]).filter(|f| f.filt_enabled != 0);
                            let det = t_detunes.map_or(0.0, |ds| ds[idx]);
                            let vol = t_vols.map_or(15, |vs| vs[idx]);
                            layers.push((&t_genomes[idx], f_opt, det, vol));
                        }
                        (layers, vm)
                    })
                    .collect();

            let valid_targets: Vec<(usize, &[NoteSample], &[AudioFeatures], f32)> =
                prepared_targets
                    .iter()
                    .enumerate()
                    .filter_map(|(m_idx, opt)| {
                        opt.as_ref()
                            .map(|(samp_sub, rf, bright)| (m_idx, *samp_sub, rf.as_slice(), *bright))
                    })
                    .collect();

            eval_cross_matrix_buckets_ms_ex(
                &valid_targets,
                num_targets,
                &all_tier_specs,
                multispeed,
                &renderer,
                aa_decim,
                use_par,
                out_slice,
            );
            0
        }),
    )
}

/// Evaluates a grid of `FilterSpec` candidates in parallel using `rayon`.
/// `genomes` may have length `1` (shared across all samples) or `num_samples`.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_eval_filter_grid(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samples: *const NoteSample,
    num_samples: usize,
    genomes: *const SidGenome,
    num_genomes: usize,
    filters: *const FilterSpec,
    num_filters: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    voices_mode: i32,
    brightness: f32,
    out_losses: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if num_genomes != 1 && num_genomes != num_samples {
                return -1;
            }
            let Some(samp_slice) = slice_from_raw_checked(samples, num_samples) else {
                return -1;
            };
            let Some(gen_slice) = slice_from_raw_checked(genomes, num_genomes) else {
                return -1;
            };
            let Some(filt_slice) = slice_from_raw_checked(filters, num_filters) else {
                return -1;
            };
            let Some(out_slice) = slice_from_raw_mut_checked(out_losses, num_filters) else {
                return -1;
            };

            let Some(ref_feats) =
                build_ref_feats_from_ptrs(ref_wavs, ref_lens, samp_slice, sample_rate, false)
            else {
                return -1;
            };
            let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
            let losses = eval_filter_grid_parallel(
                samp_slice,
                &ref_feats,
                gen_slice,
                filt_slice,
                voices_mode,
                brightness,
                &renderer,
            );
            if losses.len() != out_slice.len() {
                return -1;
            }
            out_slice.copy_from_slice(&losses);
            0
        }),
    )
}

unsafe fn render_sf2_probe_internal(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    velocity: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    if out_buf.is_null() || out_len == 0 {
        return crate::sf2_synth::sanitize_probe_durations(
            gate_sec,
            total_sec,
            sample_rate.max(8000),
        )
        .0;
    }

    let progs_slice: &[i32] = slice_from_raw_checked(progs, num_progs).unwrap_or(&[]);

    let sf2_str = if sf2_path.is_null() {
        ""
    } else {
        CStr::from_ptr(sf2_path).to_str().unwrap_or("")
    };

    let perc = is_perc != 0;
    let fallback_with_vel = || {
        let mut w = render_fallback_probe(
            progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            perc,
        );
        let ref_vel = if perc { 100u8 } else { 96u8 };
        if velocity != ref_vel {
            let gain = ((velocity.clamp(1, 127) as f32) / (ref_vel as f32))
                .powi(2)
                .clamp(0.05, 1.35);
            for s in &mut w {
                *s = (*s * gain).clamp(-1.0, 1.0);
            }
        }
        w
    };
    let wav = if !sf2_str.trim().is_empty() {
        match render_sf2_probe_with_vel(
            sf2_str,
            progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            perc,
            velocity,
        ) {
            Ok(w) => w,
            Err(_) => fallback_with_vel(),
        }
    } else {
        fallback_with_vel()
    };

    write_f32_out(&wav, out_buf, out_len)
}

/// Renders a probe note via `rustysynth` from `sf2_path`, or falls back to a deterministic
/// synthetic probe if `sf2_path` is null/empty or fails to load (velocity 96 melodic / 100 perc).
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_probe(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let vel = if is_perc != 0 { 100 } else { 96 };
            render_sf2_probe_internal(
                sf2_path,
                progs,
                num_progs,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate,
                is_perc,
                vel,
                out_buf,
                out_len,
            )
        }),
    )
}

/// Velocity-aware variant of `chipforge_render_sf2_probe` taking an explicit MIDI velocity (`1..=127`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_probe_vel(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    velocity: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            render_sf2_probe_internal(
                sf2_path,
                progs,
                num_progs,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate,
                is_perc,
                velocity,
                out_buf,
                out_len,
            )
        }),
    )
}

/// Unnormalized SF2 probe with explicit MIDI velocity (`1..=127`), CC7 (`0..=127`), and CC11 (`0..=127`).
/// Preserves intrinsic SoundFont preset gain for song-level loudness calibration.
/// Returns `0` when `sf2_path` is null/empty or fails to load (never fabricates a synthetic fallback).
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_probe_raw(
    sf2_path: *const c_char,
    progs: *const i32,
    num_progs: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    is_perc: u8,
    velocity: u8,
    cc7: u8,
    cc11: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(8000);
            if sf2_path.is_null() {
                return 0;
            }
            let sf2_str = CStr::from_ptr(sf2_path).to_str().unwrap_or("");
            if sf2_str.trim().is_empty() {
                return 0;
            }
            let progs_slice: &[i32] = if num_progs == 0 {
                &[]
            } else {
                match slice_from_raw_checked(progs, num_progs) {
                    Some(s) => s,
                    None => return 0,
                }
            };
            if out_buf.is_null() || out_len == 0 {
                if crate::sf2_synth::load_soundfont_cached(sf2_str).is_err() {
                    return 0;
                }
                return crate::sf2_synth::sanitize_probe_durations(gate_sec, total_sec, sr).0;
            }
            match crate::sf2_synth::render_sf2_probe_raw(
                sf2_str,
                progs_slice,
                midi_pitch,
                gate_sec,
                total_sec,
                sr,
                is_perc != 0,
                velocity,
                cc7,
                cc11,
            ) {
                Ok(wav) => write_f32_out(&wav, out_buf, out_len),
                Err(_) => 0,
            }
        }),
    )
}

/// Multi-layer SF2 combo probe: renders each `Sf2MixLayer` (bank, prog, gain, transpose) on an
/// isolated synthesizer instance, sums with layer weights, and peak-normalizes. Falls back to a
/// weighted deterministic synthetic probe if `sf2_path` is null/empty or fails to load.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
#[no_mangle]
pub unsafe extern "C" fn chipforge_render_sf2_combo_probe(
    sf2_path: *const c_char,
    layers: *const Sf2MixLayer,
    num_layers: usize,
    midi_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sample_rate: u32,
    velocity: u8,
    out_buf: *mut f32,
    out_len: usize,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let sr = sample_rate.max(8000);
            if out_buf.is_null() || out_len == 0 {
                return crate::sf2_synth::sanitize_probe_durations(gate_sec, total_sec, sr).0;
            }

            let layers_slice: &[Sf2MixLayer] =
                slice_from_raw_checked(layers, num_layers).unwrap_or(&[]);

            let sf2_str = if sf2_path.is_null() {
                ""
            } else {
                CStr::from_ptr(sf2_path).to_str().unwrap_or("")
            };

            let fallback_combo = || {
                let (total_samples, _) =
                    crate::sf2_synth::sanitize_probe_durations(gate_sec, total_sec, sr);
                let mut acc = vec![0.0f32; total_samples];
                if layers_slice.is_empty() {
                    acc = render_fallback_probe(
                        &[0],
                        midi_pitch,
                        gate_sec,
                        total_sec,
                        sample_rate,
                        false,
                    );
                } else {
                    for layer in layers_slice {
                        let gain = if layer.gain.is_finite() {
                            layer.gain.max(0.0)
                        } else {
                            0.0
                        };
                        if gain <= 0.0 {
                            continue;
                        }
                        let prog = layer.prog.clamp(0, 127);
                        let pitch = midi_pitch.saturating_add(layer.transpose).clamp(0, 127);
                        let is_perc = layer.bank == 128;
                        let part = render_fallback_probe(
                            &[prog],
                            pitch,
                            gate_sec,
                            total_sec,
                            sample_rate,
                            is_perc,
                        );
                        let n = acc.len().min(part.len());
                        for i in 0..n {
                            acc[i] += part[i] * gain;
                        }
                    }
                    let target_peak = if velocity == 96 {
                        0.85
                    } else {
                        let vgain = ((velocity.clamp(1, 127) as f32) / 96.0)
                            .powi(2)
                            .clamp(0.05, 1.35);
                        (0.85 * vgain).min(0.99)
                    };
                    let peak = acc.iter().fold(0.0f32, |m, &s| m.max(s.abs()));
                    if peak > 1e-5 {
                        let scale = target_peak / peak;
                        for s in &mut acc {
                            *s *= scale;
                        }
                    }
                }
                if layers_slice.is_empty() && velocity != 96 {
                    let vgain = ((velocity.clamp(1, 127) as f32) / 96.0)
                        .powi(2)
                        .clamp(0.05, 1.35);
                    let target_peak = (0.85 * vgain).min(0.99);
                    let scale = target_peak / 0.85;
                    for s in &mut acc {
                        *s = (*s * scale).clamp(-0.99, 0.99);
                    }
                }
                acc
            };

            let wav = if !sf2_str.trim().is_empty() {
                match render_sf2_combo_probe(
                    sf2_str,
                    layers_slice,
                    midi_pitch,
                    gate_sec,
                    total_sec,
                    sample_rate,
                    velocity,
                ) {
                    Ok(w) => w,
                    Err(_) => fallback_combo(),
                }
            } else {
                fallback_combo()
            };

            write_f32_out(&wav, out_buf, out_len)
        }),
    )
}

/// Applies pitch-relative filter keytracking to a GT2 cutoff byte using cached 8580/6581 LUTs.
#[no_mangle]
pub unsafe extern "C" fn chipforge_apply_filter_keytrack(
    cutoff: u8,
    midi_pitch: i32,
    filt_res: u8,
    is_6581: u8,
) -> u8 {
    ffi_guard(
        cutoff,
        AssertUnwindSafe(|| {
            sid_model::apply_filter_keytrack(cutoff, midi_pitch, filt_res, is_6581 != 0)
        }),
    )
}

/// Queries a deterministic FNV-1a hash of a bank-128 percussion kit note's SF2 sample/zone data.
/// Returns `0` when the preset/note is missing or `sf2_path` cannot be loaded.
#[no_mangle]
pub unsafe extern "C" fn chipforge_get_sf2_drum_note_hash(
    sf2_path: *const c_char,
    kit_prog: i32,
    midi_note: i32,
) -> u64 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if sf2_path.is_null() {
                return 0;
            }
            let Ok(sf2_str) = CStr::from_ptr(sf2_path).to_str() else {
                return 0;
            };
            get_sf2_drum_note_hash(sf2_str, kit_prog, midi_note).unwrap_or(0)
        }),
    )
}

/// Queries the playable MIDI key range `(min_key, max_key)` for a bank-0 GM program in `sf2_path`.
/// Returns `1` on success (writing `*out_min_key` and `*out_max_key`), or `0` on failure.
#[no_mangle]
pub unsafe extern "C" fn chipforge_get_sf2_program_keyrange(
    sf2_path: *const c_char,
    gm_program: i32,
    out_min_key: *mut i32,
    out_max_key: *mut i32,
) -> i32 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if sf2_path.is_null() || out_min_key.is_null() || out_max_key.is_null() {
                return 0;
            }
            let Ok(sf2_str) = CStr::from_ptr(sf2_path).to_str() else {
                return 0;
            };
            match get_sf2_program_keyrange(sf2_str, gm_program) {
                Ok((min_key, max_key)) => {
                    *out_min_key = min_key;
                    *out_max_key = max_key;
                    1
                }
                Err(_) => 0,
            }
        }),
    )
}

/// Optimizes a single SID percussion patch (when `enable_filter != 0`, includes per-drum HP/BP/LP
/// filter co-tuning, RingMod/Hard-Sync partials, 4x anti-aliased rendering, and dynamic tail length)
/// against `ref_wav`. Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    seed_genome: *const SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    enable_filter: u8,
    out_genome: *mut SidGenome,
    out_filter: *mut FilterSpec,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || seed_genome.is_null() || out_genome.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let samp = &*sample;
            let seed_g = &*seed_genome;

            let (best_g, best_f, init_l, best_l) = optimize_drum_patch_ex(
                wav_slice,
                samp,
                seed_g,
                iterations,
                task_seed,
                sample_rate,
                is_6581 != 0,
                multispeed,
                enable_filter != 0,
            );
            *out_genome = best_g;
            if !out_filter.is_null() {
                *out_filter = best_f;
            }
            if !out_init_loss.is_null() {
                *out_init_loss = init_l;
            }
            if !out_best_loss.is_null() {
                *out_best_loss = best_l;
            }
            0
        }),
    )
}

/// Optimizes a 2-SID percussion patch (Layer 1 = best 1v `(g1, f1)` at vol 15, Layer 2 =
/// independent 2nd SID `(g2, f2)` at 4-bit `$D418` `vol2` in `1..=15`).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_2sid_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    seed_genome: *const SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_result: *mut Drum2SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || seed_genome.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_result = optimize_drum_cross_sid_2v(
                wav_slice,
                &*sample,
                &*seed_genome,
                iterations,
                task_seed,
                sample_rate,
                is_6581 != 0,
                multispeed,
            );
            0
        }),
    )
}

/// Optimizes a Single-SID `SameChip2v` drum with per-Voice `$D417` routing (both directions + DRY layer polish).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_same_chip_2v_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    in_res2: *const Drum2SidResult,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_result: *mut Drum2SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || in_res2.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_result = optimize_drum_same_chip_2v(
                wav_slice,
                &*sample,
                &*in_res2,
                sample_rate,
                is_6581 != 0,
                multispeed,
            );
            0
        }),
    )
}

/// Optimizes a 3rd Cross-SID drum layer on top of an existing `Drum2SidResult` (`in_res2`).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_3sid_ex(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    in_res2: *const Drum2SidResult,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_result: *mut Drum3SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || in_res2.is_null() || out_result.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            *out_result = optimize_drum_cross_sid_3v(
                wav_slice,
                &*sample,
                &*in_res2,
                sample_rate,
                is_6581 != 0,
                multispeed,
            );
            0
        }),
    )
}

/// Refines legato retrigger behavior (No-HR `0x81`/`0x82` LFSR-safe `D <= R <= A` vs HR `0x02`)
/// using stateful 3-note sequence synthesis. Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_legato_retrigger(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    genome: *const SidGenome,
    filter: *const FilterSpec,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    brightness: f32,
    out_genome: *mut SidGenome,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if sample.is_null() || genome.is_null() || out_genome.is_null() {
                return -1;
            }
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let samp = &*sample;
            let g = &*genome;
            let f_opt = if filter.is_null() {
                None
            } else {
                Some(&*filter)
            };

            let refined = refine_legato_retrigger(
                wav_slice,
                samp,
                g,
                f_opt,
                sample_rate,
                is_6581 != 0,
                multispeed,
                brightness,
            );
            *out_genome = refined;
            0
        }),
    )
}

/// Unified single-call drum optimizer solving all requested tiers (`Dry 1V`, `Filtered 1V`,
/// `Cross-SID 2V`, `Same-Chip 2V`, and `Cross-SID 3V`) without duplicate `ref_feat` extraction
/// or redundant Stage 1-6 1V re-optimizations. Returns `0` on success, `-1` on invalid args.
#[no_mangle]
pub unsafe extern "C" fn chipforge_optimize_drum_all_tiers_ex(
    ref_wav: *const f32,
    ref_len: usize,
    gate_sec: f32,
    midi_pitch: i32,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    iterations: u32,
    task_seed: u64,
    enable_cross_sid: u8,
    enable_same_chip_2v: u8,
    enable_3sid: u8,
    seed_genome: *const SidGenome,
    out_dry_genome: *mut SidGenome,
    out_dry_loss: *mut f32,
    out_2sid_res: *mut Drum2SidResult,
    out_same_chip_res: *mut Drum2SidResult,
    out_3sid_res: *mut Drum3SidResult,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            let Some(wav_slice) = slice_from_raw_checked(ref_wav, ref_len) else {
                return -1;
            };
            let seed = if seed_genome.is_null() {
                SidGenome::default()
            } else {
                *seed_genome
            };
            let (dry_g, dry_loss, res2, same_chip_res, res3) = optimize_drum_all_tiers_ex(
                wav_slice,
                gate_sec,
                midi_pitch,
                sample_rate,
                is_6581 != 0,
                multispeed,
                iterations,
                task_seed,
                enable_cross_sid != 0,
                enable_same_chip_2v != 0,
                enable_3sid != 0,
                &seed,
            );
            if !out_dry_genome.is_null() {
                *out_dry_genome = dry_g;
            }
            if !out_dry_loss.is_null() {
                *out_dry_loss = dry_loss;
            }
            if !out_2sid_res.is_null() {
                *out_2sid_res = res2;
            }
            if !out_same_chip_res.is_null() {
                *out_same_chip_res = same_chip_res;
            }
            if !out_3sid_res.is_null() {
                *out_3sid_res = res3;
            }
            0
        }),
    )
}

#[no_mangle]
pub extern "C" fn chipforge_set_active_workers_hint(workers: usize) {
    crate::cuda_backend::set_active_workers_hint(workers);
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_load_neural_seed_model(
    path_ptr: *const c_char,
    max_seeds: u8,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if path_ptr.is_null() {
                return -1;
            }
            let Ok(path_str) = CStr::from_ptr(path_ptr).to_str() else {
                return -1;
            };
            match nn_seed::load_neural_seed_model(path_str, max_seeds) {
                Ok(k) => k as i32,
                Err(_) => -1,
            }
        }),
    )
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeDiscoverHit {
    pub target_idx: u32,
    pub score: f32,
    pub patch_hash: u64,
    pub genome: sid_model::SidGenome,
    pub filter: sid_model::FilterSpec,
    pub is_ringmod_or_sync: u8,
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_extract_ref_erb_sig(
    wav_ptr: *const f32,
    wav_len: i32,
    sr: u32,
    midi_pitch: i32,
    gate_sec: f32,
    out_sig444: *mut f32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if wav_ptr.is_null() || out_sig444.is_null() || wav_len <= 0 || sr == 0 || !gate_sec.is_finite() {
                return -1;
            }
            let wav = std::slice::from_raw_parts(wav_ptr, wav_len as usize);
            let trimmed = autotune::trim_preroll_silence(wav, sr);
            let trimmed_samples = wav.len().saturating_sub(trimmed.len());
            let trim_sec = trimmed_samples as f64 / sr as f64;
            let eff_gate = (gate_sec as f64 - trim_sec).max(0.02);
            let peak = trimmed.iter().copied().map(f32::abs).fold(0.0f32, f32::max);
            let feat = loss::compute_audio_features(trimmed, sr, midi_pitch, Some(eff_gate), peak);
            let sig = autotune::pack_erb_sig444(&feat);
            std::ptr::copy_nonoverlapping(sig.as_ptr(), out_sig444, 444);
            0
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_discover_score_batch(
    seed_base: u64,
    batch_count: i32,
    anchor_pitch: i32,
    gate_sec: f32,
    total_sec: f32,
    sr: u32,
    is_6581: i32,
    multispeed: i32,
    target_sigs_ptr: *const f32,
    num_targets: i32,
    score_threshold: f32,
    out_hits: *mut NativeDiscoverHit,
    max_hits: i32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if target_sigs_ptr.is_null()
                || out_hits.is_null()
                || sr == 0
                || batch_count <= 0
                || batch_count > 1_000_000
                || num_targets <= 0
                || num_targets > 65536
                || max_hits <= 0
                || !score_threshold.is_finite()
                || !gate_sec.is_finite()
                || !total_sec.is_finite()
            {
                return -1;
            }
            let Some(sig_floats) = (num_targets as usize).checked_mul(444) else {
                return -1;
            };
            let sig_slice = std::slice::from_raw_parts(target_sigs_ptr, sig_floats);
            let hits = autotune::discover_score_batch(
                seed_base,
                batch_count as usize,
                anchor_pitch,
                gate_sec as f64,
                total_sec as f64,
                sr,
                is_6581 != 0,
                multispeed,
                sig_slice,
                num_targets as usize,
                score_threshold,
                max_hits as usize,
            );
            let n = hits.len().min(max_hits as usize);
            for (i, h) in hits.into_iter().take(n).enumerate() {
                *out_hits.add(i) = NativeDiscoverHit {
                    target_idx: h.target_idx,
                    score: h.score,
                    patch_hash: h.patch_hash,
                    genome: h.genome,
                    filter: h.filter,
                    is_ringmod_or_sync: h.is_ringmod_or_sync,
                };
            }
            n as i32
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_discover_drum_score_batch(
    seed_base: u64,
    batch_count: i32,
    sr: u32,
    is_6581: i32,
    multispeed: i32,
    target_sigs_ptr: *const f32,
    num_targets: i32,
    score_threshold: f32,
    out_hits: *mut NativeDiscoverHit,
    max_hits: i32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if target_sigs_ptr.is_null()
                || out_hits.is_null()
                || sr == 0
                || batch_count <= 0
                || batch_count > 1_000_000
                || num_targets <= 0
                || num_targets > 65536
                || max_hits <= 0
                || !score_threshold.is_finite()
            {
                return -1;
            }
            let Some(sig_floats) = (num_targets as usize).checked_mul(444) else {
                return -1;
            };
            let sig_slice = std::slice::from_raw_parts(target_sigs_ptr, sig_floats);
            let hits = autotune::discover_drum_score_batch(
                seed_base,
                batch_count as usize,
                sr,
                is_6581 != 0,
                multispeed,
                sig_slice,
                num_targets as usize,
                score_threshold,
                max_hits as usize,
            );
            let n = hits.len().min(max_hits as usize);
            for (i, h) in hits.into_iter().take(n).enumerate() {
                *out_hits.add(i) = NativeDiscoverHit {
                    target_idx: h.target_idx,
                    score: h.score,
                    patch_hash: h.patch_hash,
                    genome: h.genome,
                    filter: h.filter,
                    is_ringmod_or_sync: h.is_ringmod_or_sync,
                };
            }
            n as i32
        }),
    )
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_discover_greenfield_2v3v_batch(
    seed_genomes: *const SidGenome,
    seed_filters: *const FilterSpec,
    seed_count: usize,
    anchor_pitch: i32,
    is_drum: i32,
    gate_sec: f32,
    total_sec: f32,
    sr: u32,
    is_6581: i32,
    multispeed: i32,
    target_sigs_ptr: *const f32,
    num_targets: i32,
    score_threshold: f32,
    out_hits: *mut autotune::DiscoverMultiHit,
    max_hits: i32,
) -> i32 {
    ffi_guard(
        -1,
        AssertUnwindSafe(|| {
            if target_sigs_ptr.is_null()
                || out_hits.is_null()
                || sr == 0
                || num_targets <= 0
                || num_targets > 65536
                || max_hits <= 0
                || seed_count > 4096
                || !score_threshold.is_finite()
                || !gate_sec.is_finite()
                || !total_sec.is_finite()
            {
                return -1;
            }
            let Some(sig_floats) = (num_targets as usize).checked_mul(444) else {
                return -1;
            };
            if seed_count > 0 && (seed_genomes.is_null() || seed_filters.is_null()) {
                return -1;
            }
            let mut seeds = Vec::new();
            if seed_count > 0 {
                let gs = std::slice::from_raw_parts(seed_genomes, seed_count);
                let fs = std::slice::from_raw_parts(seed_filters, seed_count);
                seeds.reserve(seed_count);
                for i in 0..seed_count {
                    seeds.push((gs[i], fs[i]));
                }
            }
            let sig_slice = std::slice::from_raw_parts(target_sigs_ptr, sig_floats);
            let hits = autotune::discover_greenfield_2v3v_batch(
                &seeds,
                anchor_pitch,
                is_drum != 0,
                gate_sec as f64,
                total_sec as f64,
                sr,
                is_6581 != 0,
                multispeed,
                sig_slice,
                num_targets as usize,
                score_threshold,
                max_hits as usize,
            );
            let n = hits.len().min(max_hits as usize);
            for (i, h) in hits.into_iter().take(n).enumerate() {
                *out_hits.add(i) = h;
            }
            n as i32
        }),
    )
}

#[cfg(test)]
mod ffi_tests;
