pub mod audio_player;
pub mod autotune;
pub mod drums;
pub mod live_synth;
pub mod loss;
pub mod resid_fp;
pub mod sf2_synth;
pub mod sid_model;

use audio_player::{
    audio_status, export_current_wav, get_scope_and_spectrum, get_scope_and_spectrum_at,
    load_pcm_buffer, pause_audio, play_audio, render_midi_preview_pcm, render_sid_preview_pcm,
    seek_audio, set_audio_loop, set_audio_speed, stop_audio, MidiPreviewNote, SidPreviewNote,
};

use autotune::{
    eval_filter_grid_parallel, eval_single_genome, optimize_instrument_sa,
    optimize_instrument_sa_ex, refine_legato_retrigger, NoteSample, SearchOptions,
};
use drums::optimize_drum_patch;
use loss::{compute_audio_features, AudioFeatures};
use sf2_synth::{render_fallback_probe, render_sf2_probe};
use sid_model::{FastGt2SidRenderer, FilterSpec, SidGenome};
use std::ffi::CStr;
use std::os::raw::c_char;
use std::slice;

#[no_mangle]
pub extern "C" fn midi2sid_dsp_version() -> u32 {
    1
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_load_midi_preview(
    sf2_path: *const c_char,
    notes: *const MidiPreviewNote,
    num_notes: usize,
    sample_rate: u32,
) -> usize {
    if notes.is_null() || num_notes == 0 {
        return load_pcm_buffer(Vec::new(), sample_rate.max(22050));
    }
    let sf2_opt = if sf2_path.is_null() {
        None
    } else {
        CStr::from_ptr(sf2_path).to_str().ok()
    };
    let slice = slice::from_raw_parts(notes, num_notes);
    let sr = sample_rate.max(22050);
    let pcm = render_midi_preview_pcm(sf2_opt, slice, sr);
    load_pcm_buffer(pcm, sr)
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_load_sid_preview(
    notes: *const SidPreviewNote,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    if notes.is_null() || num_notes == 0 {
        return load_pcm_buffer(Vec::new(), sample_rate.max(22050));
    }
    let slice = slice::from_raw_parts(notes, num_notes);
    let sr = sample_rate.max(22050);
    let pcm = render_sid_preview_pcm(slice, sr, is_6581 != 0, multispeed);
    load_pcm_buffer(pcm, sr)
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_live_note_on(
    note: *const SidPreviewNote,
    is_6581: u8,
    multispeed: i32,
    auto_release_sec: f32,
) {
    if note.is_null() {
        return;
    }
    audio_player::live_note_on(&*note, is_6581 != 0, multispeed, auto_release_sec);
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_live_note_off(pitch: i32) {
    audio_player::live_note_off(pitch);
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_live_all_notes_off() {
    audio_player::live_all_notes_off();
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_load_sid_audition(
    note: *const SidPreviewNote,
    _sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    if note.is_null() {
        audio_player::live_all_notes_off();
        return 0;
    }
    let n = *note;
    audio_player::live_note_on(&n, is_6581 != 0, multispeed, 0.0);
    1
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_release_audition() {
    audio_player::live_all_notes_off();
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_play() -> u8 {
    if play_audio() { 1 } else { 0 }
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_pause() {
    pause_audio();
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_stop() {
    stop_audio();
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_seek(frame_index: usize) {
    seek_audio(frame_index);
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_status(
    out_frame: *mut usize,
    out_total_frames: *mut usize,
    out_sample_rate: *mut u32,
    out_is_playing: *mut u8,
) {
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
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_get_scope(
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) {
    let mut empty_s = [];
    let mut empty_b = [];
    let s_slice = if out_scope.is_null() || scope_len == 0 {
        &mut empty_s[..]
    } else {
        slice::from_raw_parts_mut(out_scope, scope_len)
    };
    let b_slice = if out_bins.is_null() || num_bins == 0 {
        &mut empty_b[..]
    } else {
        slice::from_raw_parts_mut(out_bins, num_bins)
    };
    get_scope_and_spectrum(s_slice, b_slice);
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_get_scope_at(
    frame_pos: usize,
    out_scope: *mut f32,
    scope_len: usize,
    out_bins: *mut f32,
    num_bins: usize,
) {
    let mut empty_s = [];
    let mut empty_b = [];
    let s_slice = if out_scope.is_null() || scope_len == 0 {
        &mut empty_s[..]
    } else {
        slice::from_raw_parts_mut(out_scope, scope_len)
    };
    let b_slice = if out_bins.is_null() || num_bins == 0 {
        &mut empty_b[..]
    } else {
        slice::from_raw_parts_mut(out_bins, num_bins)
    };
    get_scope_and_spectrum_at(frame_pos, s_slice, b_slice);
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_set_loop(start_frame: usize, end_frame: usize) {
    set_audio_loop(start_frame, end_frame);
}

#[no_mangle]
pub extern "C" fn midi2sid_audio_set_speed(speed_pct: u32) {
    set_audio_speed(speed_pct);
}

#[no_mangle]
pub unsafe extern "C" fn midi2sid_audio_export_wav(path: *const c_char) -> u8 {
    if path.is_null() {
        return 0;
    }
    let Ok(p_str) = CStr::from_ptr(path).to_str() else {
        return 0;
    };
    if export_current_wav(p_str).is_ok() { 1 } else { 0 }
}

/// Synthesizes a single `SidGenome` note into `out_buf`.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_synth_genome(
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
    if genome.is_null() {
        return 0;
    }
    let g = &*genome;
    let f_opt = if filter.is_null() { None } else { Some(&*filter) };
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
    if out_buf.is_null() || out_len == 0 {
        return wav.len();
    }
    let copy_n = wav.len().min(out_len);
    let dst = slice::from_raw_parts_mut(out_buf, copy_n);
    dst.copy_from_slice(&wav[..copy_n]);
    copy_n
}

/// Evaluates psychoacoustic patch loss between reference audio buffers and a candidate `SidGenome`.
/// Returns a negative value (`-1.0`) if input pointers are invalid.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_eval_loss(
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
    if ref_wavs.is_null() || ref_lens.is_null() || samples.is_null() || genome.is_null() || num_samples == 0 {
        return -1.0;
    }
    let wav_ptrs = slice::from_raw_parts(ref_wavs, num_samples);
    let lens = slice::from_raw_parts(ref_lens, num_samples);
    let samp_slice = slice::from_raw_parts(samples, num_samples);
    let g = &*genome;
    let f_opt = if filter.is_null() { None } else { Some(&*filter) };

    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        if wav_ptrs[i].is_null() || lens[i] == 0 {
            return -1.0;
        }
        let w = slice::from_raw_parts(wav_ptrs[i], lens[i]);
        ref_feats.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(samp_slice[i].gate_sec as f64),
            1.0,
        ));
    }
    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    eval_single_genome(g, samp_slice, &ref_feats, f_opt, voices_mode, brightness, &renderer)
}

/// Optimizes an instrument `SidGenome` using coarse sweep + multi-restart Simulated Annealing + polish.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_optimize_instrument(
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
    if ref_wavs.is_null()
        || ref_lens.is_null()
        || samples.is_null()
        || seed_genome.is_null()
        || out_best_genome.is_null()
        || num_samples == 0
    {
        return -1;
    }
    let wav_ptrs = slice::from_raw_parts(ref_wavs, num_samples);
    let lens = slice::from_raw_parts(ref_lens, num_samples);
    let samp_slice = slice::from_raw_parts(samples, num_samples);
    let seed_g = &*seed_genome;
    let f_opt = if section_filter.is_null() {
        None
    } else {
        Some(&*section_filter)
    };

    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        if wav_ptrs[i].is_null() || lens[i] == 0 {
            return -1;
        }
        let w = slice::from_raw_parts(wav_ptrs[i], lens[i]);
        ref_feats.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(samp_slice[i].gate_sec as f64),
            1.0,
        ));
    }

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
}

/// Extended version of `midi2sid_optimize_instrument` accepting `SearchOptions` (null => defaults).
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_optimize_instrument_ex(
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
    if ref_wavs.is_null()
        || ref_lens.is_null()
        || samples.is_null()
        || seed_genome.is_null()
        || out_best_genome.is_null()
        || num_samples == 0
    {
        return -1;
    }
    let wav_ptrs = slice::from_raw_parts(ref_wavs, num_samples);
    let lens = slice::from_raw_parts(ref_lens, num_samples);
    let samp_slice = slice::from_raw_parts(samples, num_samples);
    let seed_g = &*seed_genome;
    let f_opt = if section_filter.is_null() {
        None
    } else {
        Some(&*section_filter)
    };

    let search_opts = if opts.is_null() {
        SearchOptions::default()
    } else {
        let raw = &*opts;
        let expected_sz = std::mem::size_of::<SearchOptions>();
        if raw.struct_size != 0 && (raw.struct_size as usize) < expected_sz {
            let mut base = SearchOptions::default();
            let dst = slice::from_raw_parts_mut(
                &mut base as *mut SearchOptions as *mut u8,
                expected_sz,
            );
            let src = slice::from_raw_parts(opts as *const u8, raw.struct_size as usize);
            dst[..src.len()].copy_from_slice(src);
            base.struct_size = expected_sz as u32;
            base
        } else {
            *raw
        }
    };

    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        if wav_ptrs[i].is_null() || lens[i] == 0 {
            return -1;
        }
        let w = slice::from_raw_parts(wav_ptrs[i], lens[i]);
        ref_feats.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(samp_slice[i].gate_sec as f64),
            1.0,
        ));
    }

    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    let (init_l, best_l, best_g) = optimize_instrument_sa_ex(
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
        &search_opts,
    );
    *out_best_genome = best_g;
    if !out_init_loss.is_null() {
        *out_init_loss = init_l;
    }
    if !out_best_loss.is_null() {
        *out_best_loss = best_l;
    }
    0
}

/// Evaluates a grid of `FilterSpec` candidates in parallel using `rayon`.
/// `genomes` may have length `1` (shared across all samples) or `num_samples`.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_eval_filter_grid(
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
    if ref_wavs.is_null()
        || ref_lens.is_null()
        || samples.is_null()
        || genomes.is_null()
        || filters.is_null()
        || out_losses.is_null()
        || num_samples == 0
        || (num_genomes != 1 && num_genomes != num_samples)
        || num_filters == 0
    {
        return -1;
    }
    let wav_ptrs = slice::from_raw_parts(ref_wavs, num_samples);
    let lens = slice::from_raw_parts(ref_lens, num_samples);
    let samp_slice = slice::from_raw_parts(samples, num_samples);
    let gen_slice = slice::from_raw_parts(genomes, num_genomes);
    let filt_slice = slice::from_raw_parts(filters, num_filters);
    let out_slice = slice::from_raw_parts_mut(out_losses, num_filters);

    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        if wav_ptrs[i].is_null() || lens[i] == 0 {
            return -1;
        }
        let w = slice::from_raw_parts(wav_ptrs[i], lens[i]);
        ref_feats.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(samp_slice[i].gate_sec as f64),
            1.0,
        ));
    }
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
    out_slice.copy_from_slice(&losses);
    0
}

/// Renders a probe note via `rustysynth` from `sf2_path`, or falls back to a deterministic
/// synthetic probe if `sf2_path` is null/empty or fails to load.
/// If `out_buf` is null or `out_len == 0`, returns the required sample count without writing.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_render_sf2_probe(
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
    let progs_slice: &[i32] = if progs.is_null() || num_progs == 0 {
        &[]
    } else {
        slice::from_raw_parts(progs, num_progs)
    };

    let sf2_str = if sf2_path.is_null() {
        ""
    } else {
        CStr::from_ptr(sf2_path).to_str().unwrap_or("")
    };

    let perc = is_perc != 0;
    let wav = if !sf2_str.trim().is_empty() {
        match render_sf2_probe(
            sf2_str,
            progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            perc,
        ) {
            Ok(w) => w,
            Err(_) => render_fallback_probe(
                progs_slice,
                midi_pitch,
                gate_sec,
                total_sec,
                sample_rate,
                perc,
            ),
        }
    } else {
        render_fallback_probe(
            progs_slice,
            midi_pitch,
            gate_sec,
            total_sec,
            sample_rate,
            perc,
        )
    };

    if out_buf.is_null() || out_len == 0 {
        return wav.len();
    }
    let copy_n = wav.len().min(out_len);
    let dst = slice::from_raw_parts_mut(out_buf, copy_n);
    dst.copy_from_slice(&wav[..copy_n]);
    copy_n
}

/// Optimizes a single unfiltered SID percussion patch against `ref_wav`.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_optimize_drum(
    ref_wav: *const f32,
    ref_len: usize,
    sample: *const NoteSample,
    seed_genome: *const SidGenome,
    iterations: u32,
    task_seed: u64,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
    out_best_genome: *mut SidGenome,
    out_init_loss: *mut f32,
    out_best_loss: *mut f32,
) -> i32 {
    if ref_wav.is_null()
        || ref_len == 0
        || sample.is_null()
        || seed_genome.is_null()
        || out_best_genome.is_null()
    {
        return -1;
    }
    let wav_slice = slice::from_raw_parts(ref_wav, ref_len);
    let samp = &*sample;
    let seed_g = &*seed_genome;

    let (best_g, init_l, best_l) = optimize_drum_patch(
        wav_slice,
        samp,
        seed_g,
        iterations,
        task_seed,
        sample_rate,
        is_6581 != 0,
        multispeed,
    );
    *out_best_genome = best_g;
    if !out_init_loss.is_null() {
        *out_init_loss = init_l;
    }
    if !out_best_loss.is_null() {
        *out_best_loss = best_l;
    }
    0
}

/// Refines legato retrigger behavior (No-HR `0x81`/`0x82` LFSR-safe `D <= R <= A` vs HR `0x02`)
/// using stateful 3-note sequence synthesis. Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn midi2sid_refine_legato_retrigger(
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
    if ref_wav.is_null()
        || ref_len == 0
        || sample.is_null()
        || genome.is_null()
        || out_genome.is_null()
    {
        return -1;
    }
    let wav_slice = slice::from_raw_parts(ref_wav, ref_len);
    let samp = &*sample;
    let g = &*genome;
    let f_opt = if filter.is_null() { None } else { Some(&*filter) };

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
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::loss::compute_patch_loss;
    use crate::sid_model::RESID_WAVETABLES;

    #[test]
    fn test_version_and_wavetables() {
        assert_eq!(midi2sid_dsp_version(), 1);
        assert_eq!(RESID_WAVETABLES.len(), 32768);
    }

    #[test]
    fn test_adsr_envelope_and_silence() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g = SidGenome::default();
        g.ad = 0x05; // A=0 (2ms), D=5 (168ms)
        g.sr = 0x05; // S=0 (decays to 0!), R=5
        g.wt_wave[0] = 0x21; // Sawtooth
        let (wav, env_peak) = renderer.synthesize_genome(&g, 60, 0.8, 1.0, 1, None, true);
        assert!(env_peak > 0.90, "expected full attack peak, got {env_peak}");
        let n = wav.len();
        let early_rms = (wav[..500].iter().map(|v| v * v).sum::<f32>() / 500.0).sqrt();
        let tail_rms = (wav[n - 1000..].iter().map(|v| v * v).sum::<f32>() / 1000.0).sqrt();
        assert!(early_rms > 0.05, "expected strong onset, got {early_rms}");
        assert!(tail_rms < 0.02, "expected S=0 decay to near silence, got {tail_rms}");
    }

    #[test]
    fn test_polyblep_and_combined_wavetables() {
        for &is_6581 in &[false, true] {
            let renderer = FastGt2SidRenderer::new(22050, is_6581, 1);
            for &wave in &[0x11u8, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81] {
                let mut g = SidGenome::default();
                g.ad = 0x08;
                g.sr = 0xA8;
                g.wt_wave[0] = wave;
                let (wav, peak) = renderer.synthesize_genome(&g, 64, 0.35, 1.0, 1, None, true);
                assert!(peak > 0.5);
                assert!(!wav.is_empty());
                assert!(wav.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
                let rms = (wav.iter().map(|v| v * v).sum::<f32>() / wav.len() as f32).sqrt();
                // Real MOS 6581 PST (0x71) is physically very quiet (~0.01-0.02 RMS in reSID-fp)
                let min_rms = if is_6581 && wave == 0x71 { 0.004 } else { 0.02 };
                assert!(rms > min_rms, "wave 0x{wave:02X} (6581={is_6581}) produced near-silent RMS {rms}");
            }
        }
    }

    #[test]
    fn test_svf_filter_lp_hp_bp() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g = SidGenome::default();
        g.ad = 0x08;
        g.sr = 0xF8;
        g.wt_wave[0] = 0x21; // Bright sawtooth at C5 (523 Hz)
        let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry(&g, 72, 0.4, 1.0, 1, true);
        let unfilt = renderer.apply_filter_to_dry(&dry, n_frames, has_t0, None, 0, true);
        let lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x10, // ~330 Hz LP (below 523 Hz fundamental)
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let lp_out = renderer.apply_filter_to_dry(&dry, n_frames, has_t0, Some(&lp), 0, true);
        let feat_unfilt = compute_audio_features(&unfilt, 22050, 72, Some(0.4), 1.0);
        let feat_lp = compute_audio_features(&lp_out, 22050, 72, Some(0.4), 1.0);
        assert!(
            feat_lp.sust_centroid < feat_unfilt.sust_centroid,
            "LP filter should lower centroid ({} vs {})",
            feat_lp.sust_centroid,
            feat_unfilt.sust_centroid
        );

        let hp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x60, // ~6261 Hz HP
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let hp_out = renderer.apply_filter_to_dry(&dry, n_frames, has_t0, Some(&hp), 0, true);
        let feat_hp = compute_audio_features(&hp_out, 22050, 72, Some(0.4), 1.0);
        assert!(
            feat_hp.sust_centroid > feat_unfilt.sust_centroid,
            "HP filter should raise centroid ({} vs {})",
            feat_hp.sust_centroid,
            feat_unfilt.sust_centroid
        );
    }

    #[test]
    fn test_fft_erb_features_and_loss() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g_saw = SidGenome::default();
        g_saw.wt_wave[0] = 0x21;
        g_saw.ad = 0x08;
        g_saw.sr = 0xC8;

        let mut g_tri = g_saw;
        g_tri.wt_wave[0] = 0x11;

        let (w_saw, p_saw) = renderer.synthesize_genome(&g_saw, 60, 0.5, 1.0, 1, None, true);
        let (w_tri, p_tri) = renderer.synthesize_genome(&g_tri, 60, 0.5, 1.0, 1, None, true);
        let f_saw = compute_audio_features(&w_saw, 22050, 60, Some(0.5), p_saw);
        let f_tri = compute_audio_features(&w_tri, 22050, 60, Some(0.5), p_tri);

        let self_loss = compute_patch_loss(&[f_saw.clone()], &[f_saw.clone()], &g_saw, &[1.0], 0.0);
        let cross_loss = compute_patch_loss(&[f_saw], &[f_tri], &g_tri, &[1.0], 0.0);
        assert!(self_loss < 1e-6, "self loss should be ~0, got {self_loss}");
        assert!(cross_loss > 0.1, "saw vs tri loss should be > 0.1, got {cross_loss}");
    }

    #[test]
    fn test_sa_optimization_and_filter_grid() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut target_g = SidGenome::default();
        target_g.wt_wave[0] = 0x21; // Sawtooth
        target_g.ad = 0x06;
        target_g.sr = 0xC6;

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.40,
            velocity_dyn: 1.0,
        };
        let (ref_wav, ref_peak) = renderer.synthesize_genome(&target_g, sample.midi_pitch, sample.gate_sec as f64, 1.0, 1, None, true);
        let ref_feat = compute_audio_features(&ref_wav, 22050, sample.midi_pitch, Some(sample.gate_sec as f64), ref_peak);

        let mut bad_seed = SidGenome::default();
        bad_seed.wt_wave[0] = 0x11; // Triangle
        bad_seed.ad = 0x64; // Slow attack
        bad_seed.sr = 0x34;

        let (init_loss, best_loss, best_g) = optimize_instrument_sa(
            &[sample],
            &[ref_feat.clone()],
            &bad_seed,
            None,
            220,
            42,
            1,
            1,
            0.0,
            &renderer,
        );
        assert!(
            best_loss < init_loss * 0.5,
            "SA should strongly reduce loss (init={init_loss}, best={best_loss})"
        );
        assert_eq!(best_g.wt_wave[0] & 0xF0, 0x20, "expected SA to discover sawtooth 0x21, got 0x{:02X}", best_g.wt_wave[0]);

        let filters = vec![
            FilterSpec { filt_enabled: 0, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x10, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0xF0, filt_res: 0, filt_voice_mask: 0x07, ..Default::default() },
        ];
        let losses = eval_filter_grid_parallel(&[sample], &[ref_feat], &[target_g], &filters, 1, 0.0, &renderer);
        assert_eq!(losses.len(), 3);
        assert!(losses[0] < losses[1], "unfiltered should match unfiltered target better than heavy LP ({} vs {})", losses[0], losses[1]);
    }

    #[test]
    fn test_midi2sid_optimize_drum() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome::default();
        target_g.role_ch = 2;
        target_g.ad = 0x07;
        target_g.sr = 0x06;
        target_g.gatetimer = 0x02;
        target_g.firstwave = 0x09;
        target_g.wt_len = 2;
        target_g.wt_wave[0] = 0x81;
        target_g.wt_note[0] = 0xDC;
        target_g.wt_wave[1] = 0x81;
        target_g.wt_note[1] = 0xD6;

        let sample = NoteSample {
            midi_pitch: 42,
            gate_sec: 0.16,
            velocity_dyn: 1.0,
        };
        let (ref_wav, _) = renderer.synthesize_genome(&target_g, sample.midi_pitch, 0.35, 1.0, 1, None, true);

        let mut bad_seed = SidGenome::default();
        bad_seed.ad = 0x02;
        bad_seed.sr = 0x02;
        bad_seed.wt_len = 1;
        bad_seed.wt_wave[0] = 0x11;
        bad_seed.wt_note[0] = 0x8C;

        let mut out_best = SidGenome::default();
        let mut init_loss = 0.0f32;
        let mut best_loss = 0.0f32;
        let rc = unsafe {
            midi2sid_optimize_drum(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &bad_seed,
                40,
                12345,
                sr,
                0,
                1,
                &mut out_best,
                &mut init_loss,
                &mut best_loss,
            )
        };
        assert_eq!(rc, 0);
        assert!(
            best_loss < init_loss,
            "drum optimizer should improve over bad seed (init={init_loss}, best={best_loss})"
        );
        assert_eq!(out_best.ad & 0xF0, 0x00, "drum attack nibble must be 0");
        assert!(out_best.wt_len >= 1 && out_best.wt_len <= 8);
    }

    #[test]
    fn test_midi2sid_refine_legato_retrigger() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut sust_g = SidGenome::default();
        sust_g.ad = 0x45; // A=4, D=5
        sust_g.sr = 0xC5; // S=12, R=5 (D <= R -> No-HR LFSR safe when R <= A, or let refiner pick safe)
        sust_g.gatetimer = 0x81;
        sust_g.firstwave = 0xFF;
        sust_g.wt_len = 1;
        sust_g.wt_wave[0] = 0x21;
        sust_g.wt_note[0] = 0x00;

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 1.0,
        };
        let (ref_wav, _) = renderer.synthesize_genome(&sust_g, sample.midi_pitch, sample.gate_sec as f64, 1.0, 1, None, true);

        // Start from a genome with HR and a leading 0x81 noise crack
        let mut seed_g = sust_g;
        seed_g.gatetimer = 0x02;
        seed_g.firstwave = 0x09;
        seed_g.wt_len = 2;
        seed_g.wt_wave[0] = 0x81;
        seed_g.wt_note[0] = 0xD6;
        seed_g.wt_wave[1] = 0x21;
        seed_g.wt_note[1] = 0x00;

        let mut out_g = SidGenome::default();
        let rc = unsafe {
            midi2sid_refine_legato_retrigger(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed_g,
                std::ptr::null(),
                sr,
                0,
                1,
                0.0,
                &mut out_g,
            )
        };
        assert_eq!(rc, 0);
        // Either HR >= 2 ticks or No-HR (0x81 LFSR-safe or >= 0x82)
        if (out_g.gatetimer & 0x80) != 0 {
            if out_g.gatetimer == 0x81 {
                assert!(
                    crate::sid_model::is_nohr_lfsr_safe(out_g.ad, out_g.sr),
                    "0x81 No-HR must satisfy D <= R <= A (ad=0x{:02X}, sr=0x{:02X})",
                    out_g.ad,
                    out_g.sr
                );
            }
        } else {
            assert!(out_g.gatetimer >= 0x02);
        }

        // Null pointer safety check
        let rc_err = unsafe {
            midi2sid_refine_legato_retrigger(
                std::ptr::null(),
                0,
                &sample,
                &seed_g,
                std::ptr::null(),
                sr,
                0,
                1,
                0.0,
                &mut out_g,
            )
        };
        assert_eq!(rc_err, -1);
    }

    #[test]
    fn preview_renderers_produce_non_empty_stereo_pcm() {
        let midi_notes = [MidiPreviewNote {
            start_sec: 0.0,
            dur_sec: 0.25,
            channel: 0,
            pitch: 60,
            vel: 100,
            prog: 0,
        }];
        let midi_pcm = render_midi_preview_pcm(None, &midi_notes, 44100);
        assert!(midi_pcm.len() > 20000);
        assert!(midi_pcm.iter().any(|&v| v.abs() > 0.01));

        let sid_notes = [SidPreviewNote {
            start_sec: 0.0,
            dur_sec: 0.25,
            pitch: 60,
            dyn_val: 0.9,
            genome: SidGenome {
                ad: 0x18,
                sr: 0xA6,
                firstwave: 0x09,
                gatetimer: 0x02,
                wt_len: 1,
                wt_wave: [0x21, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
                ..Default::default()
            },
            filter: FilterSpec::default(),
            has_filter: 0,
        }];
        let sid_pcm = render_sid_preview_pcm(&sid_notes, 44100, false, 1);
        assert!(sid_pcm.len() > 20000);
        assert!(sid_pcm.iter().any(|&v| v.abs() > 0.01));
    }

    fn genome_to_hex(g: &SidGenome) -> String {
        let bytes = unsafe {
            std::slice::from_raw_parts(
                g as *const SidGenome as *const u8,
                std::mem::size_of::<SidGenome>(),
            )
        };
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    #[test]
    fn test_bit_identity_guard_default_options() {
        let cases: [(i32, &[i32], f32, bool, i32, u64, usize, u32, u32, &str); 3] = [
            (
                0,
                &[48, 60, 72],
                0.70,
                false,
                1,
                1364,
                140,
                0x3f05b54d,
                0x3e7eea11,
                "195a0209000000040401ff001100000000000000000000000000000000000000000000000000000000000000400700002006000077bebf3f000080bfffffffff",
            ),
            (
                24,
                &[48, 60, 72],
                0.45,
                true,
                1,
                1388,
                140,
                0x3fa7d298,
                0x3e8ea1a5,
                "36fa02ff000011020403ff001106110000000000000000000000000000800000000000000000000000000000400700002006000077bebf3f000080bfffffffff",
            ),
            (
                52,
                &[60],
                0.70,
                false,
                2,
                1416,
                140,
                0x3fe2c74f,
                0x3e713af5,
                "48f784ff000000080701ff001100000000000000000000000000000000000000000000000000000000000000400700004003000077bebf3f000080bfffffffff",
            ),
        ];
        for (idx, &(prog, pitches, gate, is_6581, ms, task_seed, iters, exp_init_bits, exp_best_bits, exp_hex)) in cases.iter().enumerate() {
            let sr = 22050u32;
            let total_sec = gate + 0.25;
            let mut wavs = Vec::new();
            let mut samples = Vec::new();
            let mut ref_feats = Vec::new();
            for &p in pitches {
                let wav = render_fallback_probe(&[prog], p, gate, total_sec, sr, false);
                ref_feats.push(compute_audio_features(&wav, sr, p, Some(gate as f64), 1.0));
                wavs.push(wav);
                samples.push(NoteSample { midi_pitch: p, gate_sec: gate, velocity_dyn: 0.8 });
            }
            let mut seed_g = SidGenome::default();
            seed_g.ad = 0x19;
            seed_g.sr = 0xA8;
            seed_g.wt_len = 2;
            seed_g.wt_wave[0] = 0x41;
            seed_g.wt_wave[1] = 0x21;
            let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);

            let (init_old, best_old, g_old) = optimize_instrument_sa(
                &samples, &ref_feats, &seed_g, None, iters, task_seed, 1, ms, 0.0, &renderer,
            );
            let (init_ex, best_ex, g_ex) = optimize_instrument_sa_ex(
                &samples, &ref_feats, &seed_g, None, iters, task_seed, 1, ms, 0.0, &renderer, &SearchOptions::default(),
            );

            assert_eq!(init_old.to_bits(), exp_init_bits, "case {idx} init_old");
            assert_eq!(best_old.to_bits(), exp_best_bits, "case {idx} best_old hex={}", genome_to_hex(&g_old));
            assert_eq!(genome_to_hex(&g_old), exp_hex, "case {idx} hex_old");

            assert_eq!(init_ex.to_bits(), init_old.to_bits(), "case {idx} init_ex vs old");
            assert_eq!(best_ex.to_bits(), best_old.to_bits(), "case {idx} best_ex vs old");
            assert_eq!(genome_to_hex(&g_ex), genome_to_hex(&g_old), "case {idx} hex_ex vs old");

            // Also verify FFI midi2sid_optimize_instrument_ex with null opts reproduces bit-identical output
            let wav_ptrs: Vec<*const f32> = wavs.iter().map(|w| w.as_ptr()).collect();
            let wav_lens: Vec<usize> = wavs.iter().map(|w| w.len()).collect();
            let mut ffi_g = SidGenome::default();
            let mut ffi_init = 0.0f32;
            let mut ffi_best = 0.0f32;
            let rc = unsafe {
                midi2sid_optimize_instrument_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &seed_g,
                    std::ptr::null(),
                    iters as u32,
                    task_seed,
                    1,
                    sr,
                    if is_6581 { 1 } else { 0 },
                    ms,
                    0.0,
                    &mut ffi_g,
                    &mut ffi_init,
                    &mut ffi_best,
                    std::ptr::null(),
                )
            };
            assert_eq!(rc, 0);
            assert_eq!(ffi_init.to_bits(), exp_init_bits, "case {idx} ffi init");
            assert_eq!(ffi_best.to_bits(), exp_best_bits, "case {idx} ffi best");
            assert_eq!(genome_to_hex(&ffi_g), exp_hex, "case {idx} ffi hex");
        }
    }

    #[test]
    fn test_extended_search_determinism_across_thread_counts() {
        let sr = 22050u32;
        let gate = 0.70f32;
        let wav = render_fallback_probe(&[40], 60, gate, gate + 0.25, sr, false);
        let ref_feat = compute_audio_features(&wav, sr, 60, Some(gate as f64), 1.0);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let seed_g = SidGenome::default();
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let opts = SearchOptions {
            max_wt_rows: 12,
            allow_wt_loop: 1,
            allow_noise_chiff_crisp: 1,
            enable_cmd_setad_setsr: 1,
            enable_cmd_porta: 0,
            enable_wave_alternation: 1,
            wildcard_pct: 15,
            restarts: 4,
            population: 8,
            parallel_restarts: 1,
            sweep_counts_in_budget: 0,
            polish_pct: 25,
            ..SearchOptions::default()
        };

        let pool1 = rayon::ThreadPoolBuilder::new().num_threads(1).build().unwrap();
        let pool16 = rayon::ThreadPoolBuilder::new().num_threads(16).build().unwrap();

        let (init1, best1, g1) = pool1.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat.clone()], &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });
        let (init16, best16, g16) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat.clone()], &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });
        let (_init16_b, best16_b, g16_b) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat], &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });

        assert_eq!(init1.to_bits(), init16.to_bits());
        assert_eq!(best1.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16));
        assert_eq!(best16.to_bits(), best16_b.to_bits());
        assert_eq!(genome_to_hex(&g16), genome_to_hex(&g16_b));
        assert!(best1 <= init1);
    }

    #[test]
    fn test_setsr_invariant_and_loop_pitch_loss() {
        use rand::rngs::SmallRng;
        use rand::SeedableRng;

        let opts = SearchOptions {
            max_wt_rows: 10,
            enable_cmd_setad_setsr: 1,
            allow_wt_loop: 1,
            enable_wave_alternation: 1,
            ..SearchOptions::default()
        };
        let mut rng = SmallRng::seed_from_u64(999);
        let mut g = SidGenome::default();
        g.sr = 0xA6;
        for step in 0..250 {
            let temp = if step % 2 == 0 { 0.8 } else { 0.25 };
            g = crate::autotune::mutate_genome_ex(&g, &mut rng, temp, 1, &opts);
            let base_s = (g.sr >> 4) & 0x0F;
            let n = (g.wt_len as usize).min(16);
            for i in 0..n {
                if g.wt_wave[i] == 0xF6 {
                    let cmd_s = (g.wt_note[i] >> 4) & 0x0F;
                    assert!(
                        cmd_s <= base_s,
                        "0xF6 sustain nibble {cmd_s} exceeded instrument S={base_s}"
                    );
                }
            }
        }

        // Loop pitch loss test: +0/+12 shimmer loop should have pitch_loss=0 (ignored by loop check),
        // while +12/+12 transposed loop should still be penalized, and 0xF5/0xF6 ignored.
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g_shimmer = SidGenome::default();
        g_shimmer.wt_len = 4;
        g_shimmer.wt_loop = 0;
        g_shimmer.wt_wave[..4].copy_from_slice(&[0x41, 0x02, 0x41, 0x02]);
        g_shimmer.wt_note[..4].copy_from_slice(&[0x00, 0x80, 0x0C, 0x80]);

        let mut g_transposed = g_shimmer;
        g_transposed.wt_note[0] = 0x0C;

        let (w_s, p_s) = renderer.synthesize_genome(&g_shimmer, 60, 0.4, 1.0, 1, None, true);
        let f_s = compute_audio_features(&w_s, 22050, 60, Some(0.4), p_s);
        let loss_shimmer_self = compute_patch_loss(&[f_s.clone()], &[f_s.clone()], &g_shimmer, &[1.0], 0.0);
        let loss_transposed = compute_patch_loss(&[f_s.clone()], &[f_s], &g_transposed, &[1.0], 0.0);
        assert!(loss_shimmer_self < 1e-6, "grounded +0/+12 shimmer should have ~0 self loss, got {loss_shimmer_self}");
        assert!(loss_transposed > 0.8, "permanently +12 transposed loop should still be penalized, got {loss_transposed}");
    }

    #[test]
    fn test_loss_sample_rate_invariance() {
        let pitches = [48, 60, 72];
        let gate = 0.70f32;
        let mut g = SidGenome::default();
        g.ad = 0x14;
        g.sr = 0xB8;
        g.wt_wave[0] = 0x21;

        let mut losses = Vec::new();
        for &sr in &[22050u32, 32000u32, 48000u32] {
            let renderer = FastGt2SidRenderer::new(sr, false, 1);
            let mut ref_feats = Vec::new();
            let mut cand_feats = Vec::new();
            let mut samples = Vec::new();
            for &p in &pitches {
                let wav = render_fallback_probe(&[81], p, gate, gate + 0.25, sr, false);
                ref_feats.push(compute_audio_features(&wav, sr, p, Some(gate as f64), 1.0));
                let (wc, ep) = renderer.synthesize_genome(&g, p, gate as f64, 0.8, 1, None, true);
                cand_feats.push(compute_audio_features(&wc, sr, p, Some(gate as f64), ep));
                samples.push(NoteSample { midi_pitch: p, gate_sec: gate, velocity_dyn: 0.8 });
            }
            let l = eval_single_genome(&g, &samples, &ref_feats, None, 1, 0.0, &renderer);
            println!(
                "SR={sr} loss={l:.4} | cand[1] rise_ms={:.2} post_flux_rms={:.4} sust_c={:.3} hf_erb={:.3} interharm={:.4}",
                cand_feats[1].onset_rise_ms, cand_feats[1].onset_post_flux_rms,
                cand_feats[1].sust_centroid, cand_feats[1].sust_erb[23], cand_feats[1].interharm_ratio
            );
            losses.push((sr, l));
        }
        let l22 = losses[0].1;
        let l32 = losses[1].1;
        let l48 = losses[2].1;
        assert!(
            (l32 - l22).abs() < 0.12 && (l48 - l22).abs() < 0.12,
            "loss should stay consistent across sample rates (22k={l22}, 32k={l32}, 48k={l48})"
        );
    }
}
