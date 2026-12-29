use super::{
    build_scope_slices, ffi_guard, ptr_mut_checked, ptr_ref_checked, slice_from_raw_checked,
    slice_from_raw_mut_checked,
};
use crate::audio_player::{
    self, audio_status, export_current_wav, get_scope_and_spectrum, get_scope_and_spectrum_at,
    load_pcm_buffer, pause_audio, play_audio, render_midi_preview_pcm, seek_audio, set_audio_loop,
    set_audio_speed, stop_audio, MidiPreviewCtrl, MidiPreviewNote, NativeTrackerPreviewSong,
    SidPreviewNote,
};
use crate::live_synth::SidSynthPatch;
use std::ffi::CStr;
use std::os::raw::c_char;
use std::panic::AssertUnwindSafe;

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
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_chips_progressive(
    song: *const NativeTrackerPreviewSong,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(song_ref) = ptr_ref_checked(song) else {
                return audio_player::load_pcm_buffer(Vec::new(), 44100);
            };
            audio_player::load_sid_preview_chips_progressive(song_ref)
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
            let Some(patch_ref) = ptr_ref_checked(patch) else {
                return;
            };
            audio_player::live_update_params(inst_id, patch_ref);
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
    out_buffered_frames: *mut usize,
    out_is_rendering: *mut u8,
) {
    ffi_guard(
        (),
        AssertUnwindSafe(|| {
            let status = audio_status();
            if let Some(out) = ptr_mut_checked(out_frame) {
                *out = status.current_frame;
            }
            if let Some(out) = ptr_mut_checked(out_total_frames) {
                *out = status.total_frames;
            }
            if let Some(out) = ptr_mut_checked(out_sample_rate) {
                *out = status.sample_rate;
            }
            if let Some(out) = ptr_mut_checked(out_is_playing) {
                *out = if status.is_playing { 1 } else { 0 };
            }
            if let Some(out) = ptr_mut_checked(out_buffered_frames) {
                *out = status.buffered_frames;
            }
            if let Some(out) = ptr_mut_checked(out_is_rendering) {
                *out = if status.is_rendering { 1 } else { 0 };
            }
        }),
    );
}

#[no_mangle]
pub extern "C" fn chipforge_audio_buffered_frames() -> usize {
    ffi_guard(0, AssertUnwindSafe(audio_player::buffered_audio_frames))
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
