use super::{
    build_scope_slices, ffi_guard, ptr_mut_checked, ptr_ref_checked, slice_from_raw_checked,
    slice_from_raw_mut_checked,
};
use crate::audio_player::{
    self, audio_status, export_current_wav, export_current_wav_normalized, get_scope_and_spectrum,
    get_scope_and_spectrum_at, load_pcm_buffer, pause_audio, play_audio, render_midi_preview_pcm,
    seek_audio, set_audio_gain_db, set_audio_loop, set_audio_speed, stop_audio, MidiPreviewCtrl,
    MidiPreviewNote, NativeTrackerPreviewSong, SidPreviewNote,
};
use crate::live_synth::SidSynthPatch;
use std::ffi::CStr;
use std::os::raw::c_char;
use std::panic::AssertUnwindSafe;

/// Renders a MIDI preview from `notes`/`ctrls` (optionally using `sf2_path`) and loads it into the audio player.
///
/// # Safety
///
/// - `sf2_path`, if non-null, must point to a valid NUL-terminated C string.
/// - `notes` must be valid for reading `num_notes` `MidiPreviewNote` items.
/// - `ctrls`, when `num_ctrls > 0`, must be valid for reading `num_ctrls` `MidiPreviewCtrl` items.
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

/// Loads and progressively renders a `NativeTrackerPreviewSong` into the audio player.
///
/// # Safety
///
/// - `song` must be non-null, aligned, and valid for reading one `NativeTrackerPreviewSong` (including its inner pointers).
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

/// Copies the current oscilloscope buffer for `voice_idx` into `out_scope[..scope_len]`.
///
/// # Safety
///
/// - `out_scope` must be non-null, aligned, and valid for writing `scope_len` `f32` samples.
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

/// Copies the current oscilloscope buffer for `chip_idx` into `out_scope[..scope_len]`.
///
/// # Safety
///
/// - `out_scope` must be non-null, aligned, and valid for writing `scope_len` `f32` samples.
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

/// Copies the oscilloscope buffer for `voice_idx` at `frame_pos` into `out_scope[..scope_len]`.
///
/// # Safety
///
/// - `out_scope` must be non-null, aligned, and valid for writing `scope_len` `f32` samples.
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

/// Copies the oscilloscope buffer for `chip_idx` at `frame_pos` into `out_scope[..scope_len]`.
///
/// # Safety
///
/// - `out_scope` must be non-null, aligned, and valid for writing `scope_len` `f32` samples.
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

/// Reads the current 25 SID register bytes for `chip_idx` into `out_regs[..len]`.
///
/// # Safety
///
/// - `out_regs` must be non-null and valid for writing `len` `u8` bytes (at least 25 bytes).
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

/// Reads the 25 SID register bytes for `chip_idx` at `frame_idx` into `out_regs[..len]`.
///
/// # Safety
///
/// - `out_regs` must be non-null and valid for writing `len` `u8` bytes (at least 25 bytes).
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

/// Triggers live SID preview notes across `count` voice layers.
///
/// # Safety
///
/// - `notes` must be valid for reading `count` `SidPreviewNote` values.
/// - `inst_ids`, if non-null, must be valid for reading `count` `u16` values.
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

/// Updates live synthesizer parameters for active instrument `inst_id`.
///
/// # Safety
///
/// - `patch` must be non-null, aligned, and valid for reading one `SidSynthPatch`.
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

/// Sets the live synthesizer speed table slices (`st_l`, `st_r`) of length `len`.
///
/// # Safety
///
/// - `st_l` and `st_r`, when non-null, must each be valid for reading `len` `u8` bytes.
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

/// Loads an interleaved stereo `f32` PCM buffer (`frames * 2` samples) into the audio player.
///
/// # Safety
///
/// - `pcm` must be valid for reading `frames * 2` `f32` samples.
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
    ffi_guard((), AssertUnwindSafe(pause_audio));
}

#[no_mangle]
pub extern "C" fn chipforge_audio_stop() {
    ffi_guard((), AssertUnwindSafe(stop_audio));
}

#[no_mangle]
pub extern "C" fn chipforge_audio_seek(frame_index: usize) {
    ffi_guard((), AssertUnwindSafe(|| seek_audio(frame_index)));
}

/// Writes current audio player playback status into any non-null output pointers.
///
/// # Safety
///
/// - Every non-null output pointer (`out_frame`, `out_total_frames`, `out_sample_rate`,
///   `out_is_playing`, `out_buffered_frames`, `out_is_rendering`) must be aligned and valid
///   for writing a single value of its pointee type.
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

/// Copies the current master oscilloscope and FFT spectrum bins into `out_scope` and `out_bins`.
///
/// # Safety
///
/// - `out_scope`, if non-null and `scope_len > 0`, must be valid for writing `scope_len` `f32` samples.
/// - `out_bins`, if non-null and `num_bins > 0`, must be valid for writing `num_bins` `f32` values.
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

/// Copies the master oscilloscope and FFT spectrum bins at `frame_pos` into `out_scope` and `out_bins`.
///
/// # Safety
///
/// - `out_scope`, if non-null and `scope_len > 0`, must be valid for writing `scope_len` `f32` samples.
/// - `out_bins`, if non-null and `num_bins > 0`, must be valid for writing `num_bins` `f32` values.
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

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeLoudnessReport {
    pub lufs: f64,
    pub peak_db: f64,
    pub gain_db: f64,
    pub duration_sec: f64,
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_gain_db(gain_db: f32) {
    ffi_guard((), AssertUnwindSafe(|| set_audio_gain_db(gain_db)));
}

/// Exports the currently loaded audio buffer as a WAV file at `path` with static dB gain.
///
/// # Safety
///
/// - `path`, if non-null, must point to a valid NUL-terminated C string.
#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_export_wav_normalized(
    path: *const c_char,
    gain_db: f32,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            if path.is_null() {
                return 0;
            }
            let Ok(p_str) = CStr::from_ptr(path).to_str() else {
                return 0;
            };
            if export_current_wav_normalized(p_str, gain_db).is_ok() {
                1
            } else {
                0
            }
        }),
    )
}

/// Analyzes ITU-R BS.1770-4 integrated loudness of a `.sng` byte buffer using the shared `chipforge_sid_core::loudness` engine.
///
/// # Safety
///
/// - `bytes` must be valid for reading `len` bytes.
/// - `out_report` must be non-null, aligned, and valid for writing one `NativeLoudnessReport`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_analyze_sng_loudness(
    bytes: *const u8,
    len: usize,
    subtune: usize,
    chip_is_6581_mask: u8,
    multispeed_override: i32,
    ntsc_override: i32,
    stereo_mode: u8,
    out_report: *mut NativeLoudnessReport,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(data) = slice_from_raw_checked(bytes, len) else {
                return 0;
            };
            let Some(dst) = ptr_mut_checked(out_report) else {
                return 0;
            };
            let chips = [
                (chip_is_6581_mask & 1) != 0,
                (chip_is_6581_mask & 2) != 0,
                (chip_is_6581_mask & 4) != 0,
            ];
            let ms_opt = if multispeed_override >= 0 {
                Some(multispeed_override)
            } else {
                None
            };
            let ntsc_opt = match ntsc_override {
                0 => Some(false),
                1 => Some(true),
                _ => None,
            };
            match chipforge_sid_core::loudness::analyze_sng_loudness(
                data,
                subtune,
                chips,
                ms_opt,
                ntsc_opt,
                stereo_mode,
            ) {
                Ok(rep) => {
                    *dst = NativeLoudnessReport {
                        lufs: rep.lufs,
                        peak_db: rep.peak_db,
                        gain_db: rep.gain_db,
                        duration_sec: rep.duration_sec,
                    };
                    1
                }
                Err(_) => 0,
            }
        }),
    )
}

/// Analyzes ITU-R BS.1770-4 integrated loudness of a `.sid` (PSID/RSID) byte buffer using the shared `chipforge_sid_core::loudness` engine.
///
/// # Safety
///
/// - `bytes` must be valid for reading `len` bytes.
/// - `out_report` must be non-null, aligned, and valid for writing one `NativeLoudnessReport`.
#[no_mangle]
pub unsafe extern "C" fn chipforge_analyze_sid_loudness(
    bytes: *const u8,
    len: usize,
    subtune: usize,
    chip_is_6581_mask: u8,
    ntsc_override: i32,
    stereo_mode: u8,
    duration_sec: f64,
    out_report: *mut NativeLoudnessReport,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(data) = slice_from_raw_checked(bytes, len) else {
                return 0;
            };
            let Some(dst) = ptr_mut_checked(out_report) else {
                return 0;
            };
            let chips = [
                (chip_is_6581_mask & 1) != 0,
                (chip_is_6581_mask & 2) != 0,
                (chip_is_6581_mask & 4) != 0,
            ];
            let ntsc_opt = match ntsc_override {
                0 => Some(false),
                1 => Some(true),
                _ => None,
            };
            match chipforge_sid_core::loudness::analyze_sid_loudness(
                data,
                subtune,
                chips,
                ntsc_opt,
                stereo_mode,
                duration_sec,
            ) {
                Ok(rep) => {
                    *dst = NativeLoudnessReport {
                        lufs: rep.lufs,
                        peak_db: rep.peak_db,
                        gain_db: rep.gain_db,
                        duration_sec: rep.duration_sec,
                    };
                    1
                }
                Err(_) => 0,
            }
        }),
    )
}

fn write_utf8_cstr(dst: *mut c_char, cap: usize, text: &str) {
    if dst.is_null() || cap == 0 {
        return;
    }
    let bytes = text.as_bytes();
    let max_copy = cap - 1;
    let mut n = bytes.len().min(max_copy);
    while n > 0 && n < bytes.len() && (bytes[n] & 0xC0) == 0x80 {
        n -= 1;
    }
    // SAFETY: Caller guarantees `dst` is valid for writing `cap` bytes.
    unsafe {
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), dst as *mut u8, n);
        *dst.add(n) = 0;
    }
}

/// Parses a `.sid` (PSID/RSID) file header and scans subtune duration/loop structure without rendering audio.
///
/// # Safety
///
/// - `bytes` must be valid for reading `len` bytes.
/// - `out_info` must be non-null, aligned, and valid for writing one `NativeSidFileInfo`.
/// - `title_buf`/`author_buf`/`released_buf`, if non-null, must be valid for writing their respective capacities.
#[no_mangle]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn chipforge_sid_inspect(
    bytes: *const u8,
    len: usize,
    subtune: i32,
    ntsc_override: i32,
    max_scan_sec: f64,
    out_info: *mut crate::audio_player::NativeSidFileInfo,
    title_buf: *mut c_char,
    title_cap: usize,
    author_buf: *mut c_char,
    author_cap: usize,
    released_buf: *mut c_char,
    released_cap: usize,
) -> u8 {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(data) = slice_from_raw_checked(bytes, len) else {
                return 0;
            };
            let Some(dst) = ptr_mut_checked(out_info) else {
                return 0;
            };
            let sub_opt = if subtune >= 0 { Some(subtune as usize) } else { None };
            let ntsc_opt = match ntsc_override {
                0 => Some(false),
                1 => Some(true),
                _ => None,
            };
            let Some((info, title, author, released)) =
                crate::audio_player::inspect_sid_file(data, sub_opt, ntsc_opt, max_scan_sec)
            else {
                return 0;
            };
            *dst = info;
            write_utf8_cstr(title_buf, title_cap, &title);
            write_utf8_cstr(author_buf, author_cap, &author);
            write_utf8_cstr(released_buf, released_cap, &released);
            1
        }),
    )
}

/// Loads a `.sid` (PSID/RSID) file into the progressive desktop audio player with full scope & register telemetry.
/// Returns total frame count, or `0` on failure.
///
/// # Safety
///
/// - `bytes` must be valid for reading `len` bytes.
#[no_mangle]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn chipforge_audio_load_sid_progressive(
    bytes: *const u8,
    len: usize,
    subtune: i32,
    chip_is_6581_mask: i32,
    ntsc_override: i32,
    stereo_mode: u8,
    duration_sec: f64,
    sample_rate: u32,
) -> usize {
    ffi_guard(
        0,
        AssertUnwindSafe(|| {
            let Some(data) = slice_from_raw_checked(bytes, len) else {
                return 0;
            };
            let sub_opt = if subtune >= 0 { Some(subtune as usize) } else { None };
            crate::audio_player::load_sid_file_progressive(
                data,
                sub_opt,
                chip_is_6581_mask,
                ntsc_override,
                stereo_mode,
                duration_sec,
                sample_rate,
            )
        }),
    )
}

/// Exports the currently loaded audio buffer as a WAV file at `path`.
///
/// # Safety
///
/// - `path`, if non-null, must point to a valid NUL-terminated C string.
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
