pub mod audio_player;
pub mod autotune;
pub mod cuda_backend;
pub mod drums;
pub mod live_synth;
pub mod loss;
pub mod resid_fp;
pub mod sf2_synth;
pub mod shared_opt;
pub mod sid_model;

use audio_player::{
    audio_status, export_current_wav, get_scope_and_spectrum, get_scope_and_spectrum_at,
    load_pcm_buffer, pause_audio, play_audio, render_midi_preview_pcm, render_sid_preview_pcm,
    seek_audio, set_audio_loop, set_audio_speed, stop_audio, MidiPreviewNote, SidPreviewNote,
};

use autotune::{
    eval_filter_grid_parallel, eval_single_genome_ex,
    focused_48k_coord_polish, optimize_instrument_sa, optimize_instrument_sa_ex,
    optimize_instrument_sa_top_k, refine_cross_sid_variants_ex, refine_instrument_variants_ex,
    refine_legato_retrigger, render_cross_sid_mix, render_cross_sid_mix_stereo,
    trim_preroll_silence, CrossSidVariantsResult, InstrumentVariantsResult, NoteSample,
    SearchOptions,
};
use drums::{eval_drum_cross_sid_loss, optimize_drum_cross_sid_2v, optimize_drum_patch_ex, Drum2SidResult};
use loss::{compute_audio_features, compute_patch_loss, AudioFeatures};
use rayon::prelude::*;
use resid_fp::downsample_2x_butterworth;
use sf2_synth::{render_fallback_probe, render_sf2_probe_with_vel};
pub use sid_model::{
    FastGt2SidRenderer, FilterSpec, SequenceLayerSpec, SidGenome, SidSequenceNote, SidSequenceTier,
    render_sidfont_sequence_stereo,
};
use std::ffi::CStr;
use std::os::raw::c_char;
use std::slice;

#[no_mangle]
pub extern "C" fn chipforge_dsp_version() -> u32 {
    1
}

#[no_mangle]
pub extern "C" fn chipforge_cuda_available() -> u8 {
    if cuda_backend::global_cuda_engine().is_some() {
        1
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn chipforge_set_worker_slot(slot: i32) {
    autotune::set_worker_slot(slot);
}

#[no_mangle]
pub extern "C" fn chipforge_get_worker_subprogress(slot: i32) -> u64 {
    autotune::get_worker_subprogress(slot)
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_midi_preview(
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
pub unsafe extern "C" fn chipforge_audio_load_sid_preview(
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
pub unsafe extern "C" fn chipforge_audio_load_sid_preview_voices(
    notes: *const SidPreviewNote,
    voice_indices: *const u8,
    num_notes: usize,
    sample_rate: u32,
    is_6581: u8,
    multispeed: i32,
) -> usize {
    if notes.is_null() || num_notes == 0 {
        return audio_player::load_pcm_buffer(Vec::new(), sample_rate.max(22050));
    }
    let slice = slice::from_raw_parts(notes, num_notes);
    let v_slice = if voice_indices.is_null() {
        &[]
    } else {
        slice::from_raw_parts(voice_indices, num_notes)
    };
    let sr = sample_rate.max(22050);
    let (pcm, voices) =
        audio_player::render_sid_preview_pcm_with_voices(slice, v_slice, sr, is_6581 != 0, multispeed);
    audio_player::load_pcm_buffer_with_voices(pcm, voices, sr)
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_get_voice_scope(
    voice_idx: u32,
    out_scope: *mut f32,
    scope_len: usize,
) -> u8 {
    if out_scope.is_null() || scope_len == 0 {
        return 0;
    }
    let dst = slice::from_raw_parts_mut(out_scope, scope_len);
    if audio_player::get_voice_scope(voice_idx as usize, dst) {
        1
    } else {
        0
    }
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_vice_stereo(mode: u8) {
    audio_player::set_vice_stereo_mode(mode);
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_live_note_on(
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
pub extern "C" fn chipforge_audio_live_note_off(pitch: i32) {
    audio_player::live_note_off(pitch);
}

#[no_mangle]
pub extern "C" fn chipforge_audio_live_all_notes_off() {
    audio_player::live_all_notes_off();
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_sid_audition(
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
pub extern "C" fn chipforge_audio_release_audition() {
    audio_player::live_all_notes_off();
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_load_stereo_pcm(
    pcm: *const f32,
    frames: usize,
    sample_rate: u32,
) -> usize {
    if pcm.is_null() || frames == 0 {
        stop_audio();
        return 0;
    }
    let slice = std::slice::from_raw_parts(pcm, frames.saturating_mul(2));
    audio_player::load_pcm_buffer(slice.to_vec(), sample_rate.max(8000))
}

#[no_mangle]
pub extern "C" fn chipforge_audio_play() -> u8 {
    if play_audio() { 1 } else { 0 }
}

#[no_mangle]
pub extern "C" fn chipforge_audio_pause() {
    pause_audio();
}

#[no_mangle]
pub extern "C" fn chipforge_audio_stop() {
    stop_audio();
}

#[no_mangle]
pub extern "C" fn chipforge_audio_seek(frame_index: usize) {
    seek_audio(frame_index);
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_status(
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
pub unsafe extern "C" fn chipforge_audio_get_scope(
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
pub unsafe extern "C" fn chipforge_audio_get_scope_at(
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
pub extern "C" fn chipforge_audio_set_loop(start_frame: usize, end_frame: usize) {
    set_audio_loop(start_frame, end_frame);
}

#[no_mangle]
pub extern "C" fn chipforge_audio_set_speed(speed_pct: u32) {
    set_audio_speed(speed_pct);
}

#[no_mangle]
pub unsafe extern "C" fn chipforge_audio_export_wav(path: *const c_char) -> u8 {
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

/// Extended version of `chipforge_synth_genome` supporting 4x anti-aliased decimation
/// (`enable_aa_decimation != 0`) and an optional minimum total duration (`min_total_sec > 0.0`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_ex(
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
    enable_aa_decimation: u8,
    min_total_sec: f32,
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
    let min_tot = if min_total_sec > 0.0 {
        Some(min_total_sec as f64)
    } else {
        None
    };
    let (wav, env_peak) = renderer.synthesize_genome_with_len_ex(
        g,
        midi_pitch,
        gate_sec as f64,
        velocity_dyn as f64,
        voices_mode,
        f_opt,
        trim_test_f0 != 0,
        enable_aa_decimation != 0,
        min_tot,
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

/// Extended single-voice synthesis supporting fractional `detune_cents` (16-bit SID pitch),
/// 4x anti-aliased decimation (`enable_aa_decimation != 0`), and minimum duration (`min_total_sec > 0.0`).
#[no_mangle]
pub unsafe extern "C" fn chipforge_synth_genome_detuned_ex(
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
    detune_cents: f32,
    enable_aa_decimation: u8,
    min_total_sec: f32,
    out_buf: *mut f32,
    out_len: usize,
    out_env_peak: *mut f32,
) -> usize {
    if genome.is_null() {
        return 0;
    }
    let g = &*genome;
    let f_opt = if filter.is_null() { None } else { Some(&*filter) };
    let f_enabled_opt = f_opt.filter(|f| f.filt_enabled != 0);
    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    let min_tot = if min_total_sec > 0.0 {
        Some(min_total_sec as f64)
    } else {
        None
    };
    let aa_decim = enable_aa_decimation != 0;
    let (dry, n_frames, has_t0, env_peak) = renderer.synthesize_prefilter_dry_with_len_detuned_ex(
        g,
        midi_pitch,
        gate_sec as f64,
        velocity_dyn as f64,
        voices_mode,
        trim_test_f0 != 0,
        detune_cents,
        aa_decim,
        min_tot,
    );
    let wav = renderer.apply_filter_to_dry_ex(
        &dry,
        n_frames,
        has_t0,
        f_enabled_opt,
        g.role_ch,
        trim_test_f0 != 0,
        aa_decim,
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
}

unsafe fn build_ref_feats_from_ptrs(
    ref_wavs: *const *const f32,
    ref_lens: *const usize,
    samp_slice: &[NoteSample],
    sample_rate: u32,
    enable_onset_align: bool,
) -> Option<Vec<AudioFeatures>> {
    let num_samples = samp_slice.len();
    let wav_ptrs = slice::from_raw_parts(ref_wavs, num_samples);
    let lens = slice::from_raw_parts(ref_lens, num_samples);
    let mut ref_feats: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
    for i in 0..num_samples {
        if wav_ptrs[i].is_null() || lens[i] == 0 {
            return None;
        }
        let w_raw = slice::from_raw_parts(wav_ptrs[i], lens[i]);
        let (w, effective_gate) = if enable_onset_align {
            let w_trim = trim_preroll_silence(w_raw, sample_rate);
            let trimmed_samples = w_raw.len().saturating_sub(w_trim.len());
            let trim_sec = trimmed_samples as f64 / (sample_rate.max(1) as f64);
            let eff_g = ((samp_slice[i].gate_sec as f64) - trim_sec).max(0.05);
            (w_trim, eff_g)
        } else {
            (w_raw, samp_slice[i].gate_sec as f64)
        };
        ref_feats.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(effective_gate),
            1.0,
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
) -> Vec<(&'a SidGenome, Option<&'a FilterSpec>, f32, u8)> {
    let g_slice = slice::from_raw_parts(genomes, num_layers);
    let f_slice = (!filters.is_null()).then(|| slice::from_raw_parts(filters, num_layers));
    let d_slice = (!detunes_cents.is_null()).then(|| slice::from_raw_parts(detunes_cents, num_layers));
    let v_slice = (!layer_vols.is_null()).then(|| slice::from_raw_parts(layer_vols, num_layers));
    let mut layers = Vec::with_capacity(num_layers);
    for k in 0..num_layers {
        let f_opt = f_slice.and_then(|fs| (fs[k].filt_enabled != 0).then_some(&fs[k]));
        let det = d_slice.map_or(0.0, |ds| ds[k]);
        let vol = v_slice.map_or(15, |vs| vs[k]);
        layers.push((&g_slice[k], f_opt, det, vol));
    }
    layers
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
    if ref_wavs.is_null() || ref_lens.is_null() || samples.is_null() || genome.is_null() || num_samples == 0 {
        return -1.0;
    }
    let samp_slice = slice::from_raw_parts(samples, num_samples);
    let g = &*genome;
    let f_opt = if filter.is_null() { None } else { Some(&*filter) };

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
    eval_single_genome_ex(
        g,
        samp_slice,
        &ref_feats,
        f_opt,
        voices_mode,
        brightness,
        &renderer,
        enable_aa_decimation != 0,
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
    if ref_wavs.is_null()
        || ref_lens.is_null()
        || samples.is_null()
        || genomes.is_null()
        || num_samples == 0
        || num_layers == 0
        || num_layers > 3
    {
        return -1.0;
    }
    let samp_slice = slice::from_raw_parts(samples, num_samples);
    let Some(ref_feats) = build_ref_feats_from_ptrs(
        ref_wavs,
        ref_lens,
        samp_slice,
        sample_rate,
        enable_onset_align != 0,
    ) else {
        return -1.0;
    };
    let layers = collect_layer_tuples(genomes, filters, detunes_cents, layer_vols, num_layers);
    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    let aa_decim = enable_aa_decimation != 0;

    if num_layers == 1 {
        return eval_single_genome_ex(
            layers[0].0,
            samp_slice,
            &ref_feats,
            layers[0].1,
            voices_mode,
            brightness,
            &renderer,
            aa_decim,
        );
    }

    let mut cand_feats = Vec::with_capacity(num_samples);
    let mut dyns = Vec::with_capacity(num_samples);
    for s in samp_slice {
        let (mix, ep_max) = render_cross_sid_mix(&layers, s, &renderer, aa_decim);
        cand_feats.push(compute_audio_features(
            &mix,
            renderer.sr,
            s.midi_pitch,
            Some(s.gate_sec as f64),
            ep_max,
        ));
        dyns.push(s.velocity_dyn);
    }
    compute_patch_loss(&ref_feats, &cand_feats, layers[0].0, &dyns, brightness)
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
    if ref_wav.is_null()
        || ref_len == 0
        || sample.is_null()
        || genomes.is_null()
        || num_layers == 0
        || num_layers > 3
    {
        return -1.0;
    }
    let wav_slice = slice::from_raw_parts(ref_wav, ref_len);
    let samp = &*sample;
    let layers = collect_layer_tuples(genomes, filters, detunes_cents, layer_vols, num_layers);
    eval_drum_cross_sid_loss(
        wav_slice,
        samp,
        &layers,
        sample_rate,
        is_6581 != 0,
        multispeed,
        enable_aa_decimation != 0,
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

unsafe fn decode_search_options(opts: *const SearchOptions) -> SearchOptions {
    if opts.is_null() {
        return SearchOptions::default();
    }
    let expected_sz = std::mem::size_of::<SearchOptions>();
    let caller_sz = (opts as *const u32).read_unaligned() as usize;
    if caller_sz == 0 {
        return *opts;
    }
    // Phase 3a 20-byte SearchOptions had 19 defined bytes + 1 trailing padding byte at offset 19.
    // Clamp copy_len to 19 when caller_sz == 20 so trailing padding cannot clobber enable_aa_decimation.
    let defined_caller_sz = if caller_sz == 20 { 19 } else { caller_sz };
    let copy_len = defined_caller_sz.min(expected_sz);
    let mut base = SearchOptions::default();
    let dst = slice::from_raw_parts_mut(
        &mut base as *mut SearchOptions as *mut u8,
        expected_sz,
    );
    let src = slice::from_raw_parts(opts as *const u8, copy_len);
    dst[..copy_len].copy_from_slice(src);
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
        if wav_ptrs[i].is_null() || lens[i] == 0 {
            return None;
        }
        let w_raw: &'a [f32] = slice::from_raw_parts(wav_ptrs[i], lens[i]);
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
        ref_feats_full.push(compute_audio_features(
            w,
            sample_rate,
            samp_slice[i].midi_pitch,
            Some(eff_g),
            1.0,
        ));
    }
    Some((trimmed_refs, ref_feats_full))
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
    if ref_wavs.is_null()
        || ref_lens.is_null()
        || samples.is_null()
        || dry_winner.is_null()
        || out_result.is_null()
        || num_samples == 0
    {
        return -1;
    }
    let wav_ptrs = slice::from_raw_parts(ref_wavs, num_samples);
    let lens = slice::from_raw_parts(ref_lens, num_samples);
    let samp_slice = slice::from_raw_parts(samples, num_samples);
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
    *out_result = refine_instrument_variants_ex(
        &*dry_winner,
        samp_slice,
        &ref_feats,
        multispeed,
        brightness,
        &renderer,
        &search_opts,
    );
    0
}

/// Optimizes Cross-SID 2-voice and 3-voice multi-filter layerings starting from the best 1v
/// `(base_g1, base_f1)` using Sequential Residual Layering + Alternating Block-Coordinate Polish.
/// Returns `0` on success, `-1` on invalid arguments.
#[no_mangle]
pub unsafe extern "C" fn chipforge_refine_cross_sid_variants_ex(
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
    out_res: *mut CrossSidVariantsResult,
) -> i32 {
    if base_g1.is_null()
        || ref_wav_ptrs.is_null()
        || ref_wav_lens.is_null()
        || samples.is_null()
        || out_res.is_null()
        || num_samples == 0
    {
        return -1;
    }
    let wav_ptrs = slice::from_raw_parts(ref_wav_ptrs, num_samples);
    let lens = slice::from_raw_parts(ref_wav_lens, num_samples);
    let samp_slice = slice::from_raw_parts(samples, num_samples);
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

    let f1 = if base_f1.is_null() {
        FilterSpec::default()
    } else {
        *base_f1
    };
    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    *out_res = refine_cross_sid_variants_ex(
        &*base_g1,
        &f1,
        samp_slice,
        &ref_feats,
        multispeed,
        brightness,
        &renderer,
        &search_opts,
    );
    0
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
    if genomes.is_null() || num_layers == 0 || num_layers > 3 {
        return 0;
    }
    let g_slice = slice::from_raw_parts(genomes, num_layers);
    let f_slice = if filters.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(filters, num_layers))
    };
    let d_slice = if detune_cents.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(detune_cents, num_layers))
    };
    let v_slice = if layer_vol.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(layer_vol, num_layers))
    };
    let mut layers: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> =
        Vec::with_capacity(num_layers);
    for k in 0..num_layers {
        let f_opt = f_slice.and_then(|fs| {
            if fs[k].filt_enabled != 0 {
                Some(&fs[k])
            } else {
                None
            }
        });
        let det = d_slice.map_or(0.0, |ds| ds[k]);
        let vol = v_slice.map_or(15, |vs| vs[k]);
        layers.push((&g_slice[k], f_opt, det, vol));
    }
    let sample = NoteSample {
        midi_pitch,
        gate_sec,
        velocity_dyn,
    };
    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    let (wav, _) = render_cross_sid_mix(&layers, &sample, &renderer, enable_aa_decimation != 0);
    if out_buf.is_null() || out_len == 0 {
        return wav.len();
    }
    let copy_n = wav.len().min(out_len);
    let dst = slice::from_raw_parts_mut(out_buf, copy_n);
    dst.copy_from_slice(&wav[..copy_n]);
    copy_n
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
    if genomes.is_null() || num_layers == 0 || num_layers > 3 {
        return 0;
    }
    let g_slice = slice::from_raw_parts(genomes, num_layers);
    let f_slice = if filters.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(filters, num_layers))
    };
    let d_slice = if detune_cents.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(detune_cents, num_layers))
    };
    let v_slice = if layer_vol.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(layer_vol, num_layers))
    };
    let mut layers: Vec<(&SidGenome, Option<&FilterSpec>, f32, u8)> =
        Vec::with_capacity(num_layers);
    for k in 0..num_layers {
        let f_opt = f_slice.and_then(|fs| {
            if fs[k].filt_enabled != 0 {
                Some(&fs[k])
            } else {
                None
            }
        });
        let det = d_slice.map_or(0.0, |ds| ds[k]);
        let vol = v_slice.map_or(15, |vs| vs[k]);
        layers.push((&g_slice[k], f_opt, det, vol));
    }
    let sample = NoteSample {
        midi_pitch,
        gate_sec,
        velocity_dyn,
    };
    let renderer = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);
    let (wav, _) =
        render_cross_sid_mix_stereo(&layers, &sample, &renderer, enable_aa_decimation != 0);
    if out_buf.is_null() || out_len == 0 {
        return wav.len();
    }
    let copy_n = wav.len().min(out_len);
    let dst = slice::from_raw_parts_mut(out_buf, copy_n);
    dst.copy_from_slice(&wav[..copy_n]);
    copy_n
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
    if tiers.is_null() || n_tiers == 0 || layer_genomes.is_null() || n_layers == 0 {
        return 0;
    }
    let sr = sample_rate.max(8000);
    let req_frames = ((total_sec.max(0.05) as f64) * (sr as f64)).round().max(1.0) as usize;
    if out_interleaved_stereo.is_null() || out_frames == 0 {
        return req_frames;
    }

    let t_slice = slice::from_raw_parts(tiers, n_tiers);
    let g_slice = slice::from_raw_parts(layer_genomes, n_layers);
    let f_slice = if layer_filters.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(layer_filters, n_layers))
    };
    let d_slice = if layer_detune_cents.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(layer_detune_cents, n_layers))
    };
    let v_slice = if layer_vols.is_null() {
        None
    } else {
        Some(slice::from_raw_parts(layer_vols, n_layers))
    };
    let mut layer_specs = Vec::with_capacity(n_layers);
    for k in 0..n_layers {
        layer_specs.push(SequenceLayerSpec {
            genome: g_slice[k],
            filter: f_slice.map_or_else(FilterSpec::default, |fs| fs[k]),
            detune_cents: d_slice.map_or(0.0, |ds| ds[k]),
            vol: v_slice.map_or(15, |vs| vs[k]),
        });
    }
    let n_slice: &[SidSequenceNote] = if notes.is_null() || n_notes == 0 {
        &[]
    } else {
        slice::from_raw_parts(notes, n_notes)
    };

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
        let dst = slice::from_raw_parts_mut(out_interleaved_stereo, copy_floats);
        dst.copy_from_slice(&wav[..copy_floats]);
    }
    copy_frames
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
    if tiers.is_null() || n_tiers == 0 || layer_genomes.is_null() || n_layers == 0 {
        stop_audio();
        return 0;
    }
    let sr = sample_rate.max(8000);
    let t_slice = slice::from_raw_parts(tiers, n_tiers);
    let g_slice = slice::from_raw_parts(layer_genomes, n_layers);
    let f_slice = if layer_filters.is_null() { None } else { Some(slice::from_raw_parts(layer_filters, n_layers)) };
    let d_slice = if layer_detune_cents.is_null() { None } else { Some(slice::from_raw_parts(layer_detune_cents, n_layers)) };
    let v_slice = if layer_vols.is_null() { None } else { Some(slice::from_raw_parts(layer_vols, n_layers)) };
    let mut layer_specs = Vec::with_capacity(n_layers);
    for k in 0..n_layers {
        layer_specs.push(SequenceLayerSpec {
            genome: g_slice[k],
            filter: f_slice.map_or_else(FilterSpec::default, |fs| fs[k]),
            detune_cents: d_slice.map_or(0.0, |ds| ds[k]),
            vol: v_slice.map_or(15, |vs| vs[k]),
        });
    }
    let n_slice: &[SidSequenceNote] = if notes.is_null() || n_notes == 0 {
        &[]
    } else {
        slice::from_raw_parts(notes, n_notes)
    };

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

    let (init_l, best_l, best_g) = if search_opts.enable_48k_polish != 0 && sample_rate >= 44100 {
        let half_sr = (sample_rate / 2).max(8000);
        let aa_decim = search_opts.enable_aa_decimation != 0;

        let mut ref_feats_half: Vec<AudioFeatures> = Vec::with_capacity(num_samples);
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

        let renderer_half = FastGt2SidRenderer::new(half_sr, is_6581 != 0, multispeed);
        let renderer_full = FastGt2SidRenderer::new(sample_rate, is_6581 != 0, multispeed);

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

        let (_init_half, _best_half, _best_g_half, top_cands) = optimize_instrument_sa_top_k(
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

        let mut best_full_loss = init_loss_full;
        let mut best_full_genome = *seed_g;
        for (l, _idx, cand) in scored_full {
            if l < best_full_loss {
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
    let vel = if is_perc != 0 { 100 } else { 96 };
    render_sf2_probe_internal(
        sf2_path, progs, num_progs, midi_pitch, gate_sec, total_sec, sample_rate, is_perc, vel, out_buf, out_len,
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
    render_sf2_probe_internal(
        sf2_path, progs, num_progs, midi_pitch, gate_sec, total_sec, sample_rate, is_perc, velocity, out_buf, out_len,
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
    if ref_wav.is_null()
        || ref_len == 0
        || sample.is_null()
        || seed_genome.is_null()
        || out_genome.is_null()
    {
        return -1;
    }
    let wav_slice = slice::from_raw_parts(ref_wav, ref_len);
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
    if ref_wav.is_null()
        || ref_len == 0
        || sample.is_null()
        || seed_genome.is_null()
        || out_result.is_null()
    {
        return -1;
    }
    let wav_slice = slice::from_raw_parts(ref_wav, ref_len);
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
        assert_eq!(chipforge_dsp_version(), 1);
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
    fn test_chipforge_optimize_drum() {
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
        let mut out_filter = FilterSpec::default();
        let mut init_loss = 0.0f32;
        let mut best_loss = 0.0f32;
        let rc = unsafe {
            chipforge_optimize_drum_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &bad_seed,
                40,
                12345,
                sr,
                0,
                1,
                0,
                &mut out_best,
                &mut out_filter,
                &mut init_loss,
                &mut best_loss,
            )
        };
        assert_eq!(rc, 0);
        assert_eq!(out_filter.filt_enabled, 0, "dry drum optimization must leave filter disabled");
        assert!(
            best_loss < init_loss,
            "drum optimizer should improve over bad seed (init={init_loss}, best={best_loss})"
        );
        assert_eq!(out_best.ad & 0xF0, 0x00, "drum attack nibble must be 0");
        assert!(out_best.wt_len >= 1 && out_best.wt_len <= 8);
    }

    #[test]
    fn test_chipforge_refine_legato_retrigger() {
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
            chipforge_refine_legato_retrigger(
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
            chipforge_refine_legato_retrigger(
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

        let (v_pcm, voices) = audio_player::render_sid_preview_pcm_with_voices(&sid_notes, &[2], 44100, false, 1);
        assert_eq!(v_pcm.len(), sid_pcm.len());
        assert_eq!(voices.len(), audio_player::MAX_SCOPE_VOICES);
        assert!(voices[0].is_empty(), "unused voice 0 should not allocate");
        assert!(!voices[2].is_empty(), "active voice 2 should have real samples");
        assert!(voices[2].iter().any(|&s| s.abs() > 500), "voice 2 should contain audible waveform");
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
                0x3f7d909b,
                0x3efd3524,
                "0a6a02ff000000020601ff001100000000000000000000000000000000000000000000000000000000000000400700002006000077bebf3f000080bfffffffff",
            ),
            (
                24,
                &[48, 60, 72],
                0.45,
                true,
                1,
                1388,
                140,
                0x4015b563,
                0x3f2fc9d7,
                "2aeb82ff000000020601ff00410000000000000000000000000000000000000000000000000000000000000002070dff0000000077bebf3f000080bfffffffff",
            ),
            (
                52,
                &[60],
                0.70,
                false,
                2,
                1416,
                140,
                0x3ff15513,
                0x3f028791,
                "45fa84ff000000080601ff001100000000000000000000000000000000000000000000000000000000000000400700004003000077bebf3f000080bfffffffff",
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
            assert_eq!(init_old.to_bits(), exp_init_bits, "case {idx} init bits mismatch");
            assert_eq!(best_old.to_bits(), exp_best_bits, "case {idx} best bits mismatch");
            assert_eq!(genome_to_hex(&g_old), exp_hex, "case {idx} genome hex mismatch");

            assert_eq!(init_ex.to_bits(), init_old.to_bits(), "case {idx} init_ex vs old");
            assert_eq!(best_ex.to_bits(), best_old.to_bits(), "case {idx} best_ex vs old");
            assert_eq!(genome_to_hex(&g_ex), genome_to_hex(&g_old), "case {idx} hex_ex vs old");

            // Also verify FFI chipforge_optimize_instrument_ex with null opts reproduces bit-identical output
            let wav_ptrs: Vec<*const f32> = wavs.iter().map(|w| w.as_ptr()).collect();
            let wav_lens: Vec<usize> = wavs.iter().map(|w| w.len()).collect();
            let mut ffi_g = SidGenome::default();
            let mut ffi_init = 0.0f32;
            let mut ffi_best = 0.0f32;
            let rc = unsafe {
                chipforge_optimize_instrument_ex(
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
            assert_eq!(ffi_init.to_bits(), init_old.to_bits(), "case {idx} ffi init");
            assert_eq!(ffi_best.to_bits(), best_old.to_bits(), "case {idx} ffi best");
            assert_eq!(genome_to_hex(&ffi_g), genome_to_hex(&g_old), "case {idx} ffi hex");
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
                &[sample], &[ref_feat.clone()], &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });
        let opts_inline = SearchOptions {
            max_inner_threads: 1,
            ..opts
        };
        let (init16_inline, best16_inline, g16_inline) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat], &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts_inline,
            )
        });

        assert_eq!(init1.to_bits(), init16.to_bits());
        assert_eq!(best1.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16));
        assert_eq!(best16.to_bits(), best16_b.to_bits());
        assert_eq!(genome_to_hex(&g16), genome_to_hex(&g16_b));
        assert_eq!(init16_inline.to_bits(), init16.to_bits());
        assert_eq!(best16_inline.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g16_inline), genome_to_hex(&g16));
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
                    let safe_max = if base_s >= 2 { (base_s / 2).min(4) } else { 0 };
                    assert!(
                        cmd_s <= safe_max,
                        "0xF6 sustain nibble {cmd_s} exceeded safe_max_s={safe_max} for S={base_s}"
                    );
                }
                if g.wt_loop >= 0 && i >= (g.wt_loop as usize) {
                    assert!(
                        g.wt_wave[i] != 0xF5 && g.wt_wave[i] != 0xF6,
                        "0xF5/0xF6 command at index {i} forbidden inside wt_loop={}",
                        g.wt_loop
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
            let l = crate::autotune::eval_single_genome(&g, &samples, &ref_feats, None, 1, 0.0, &renderer);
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

    #[test]
    fn test_trim_preroll_silence_and_onset_align_loss() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome::default();
        target_g.ad = 0x06;
        target_g.sr = 0xC6;
        target_g.wt_wave[0] = 0x21;

        let gate = 0.40f32;
        let (clean_wav, _) = renderer.synthesize_genome(&target_g, 60, gate as f64, 1.0, 1, None, true);
        let pre_zeros = (0.015 * sr as f64).round() as usize; // 15 ms pre-roll
        let mut padded_wav = vec![0.0f32; pre_zeros];
        padded_wav.extend_from_slice(&clean_wav);

        let trimmed = trim_preroll_silence(&padded_wav, sr);
        let lead = (0.001 * sr as f64).round() as usize;
        assert!(
            trimmed.len() <= padded_wav.len() - pre_zeros + lead + 4,
            "expected ~14ms trimmed from 15ms pre-roll (orig={}, trimmed={})",
            padded_wav.len(),
            trimmed.len()
        );
        assert!(trimmed.len() >= clean_wav.len());

        // Slow linear ramp (0 -> 1 over 180 ms) must NOT be stripped
        let ramp_n = (0.180 * sr as f64) as usize;
        let pure_ramp: Vec<f32> = (0..ramp_n).map(|i| (i as f32) / (ramp_n as f32)).collect();
        let pure_trimmed = trim_preroll_silence(&pure_ramp, sr);
        assert_eq!(pure_trimmed.len(), pure_ramp.len(), "pure slow linear ramp should not be trimmed");

        // Modulated 440 Hz sine * 180 ms linear ramp preserves >99% of attack (< 2ms lead-in adjustment)
        let slow_ramp: Vec<f32> = (0..ramp_n)
            .map(|i| {
                let t = i as f32 / sr as f32;
                let env = (i as f32) / (ramp_n as f32);
                env * (2.0 * std::f32::consts::PI * 440.0 * t).sin()
            })
            .collect();
        let ramp_trimmed = trim_preroll_silence(&slow_ramp, sr);
        assert!(
            ramp_trimmed.len() + ((0.002 * sr as f64) as usize) >= slow_ramp.len(),
            "slow modulated linear ramp should not be stripped (orig={}, trimmed={})",
            slow_ramp.len(),
            ramp_trimmed.len()
        );

        // Verify FFI enable_onset_align=1 recovers much lower loss on 15ms zero-padded ref
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 1.0 };
        let seed_g = SidGenome { ad: 0x36, sr: 0x86, ..SidGenome::default() };
        let ptrs = [padded_wav.as_ptr()];
        let lens = [padded_wav.len()];
        let opts_no = SearchOptions { polish_pct: 25, ..SearchOptions::default() };
        let opts_yes = SearchOptions { enable_onset_align: 1, ..opts_no };
        let mut out_no = SidGenome::default();
        let mut out_yes = SidGenome::default();
        let mut init_no = 0.0f32;
        let mut best_no = 0.0f32;
        let mut init_yes = 0.0f32;
        let mut best_yes = 0.0f32;

        unsafe {
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    80, 1364, 1, sr, 0, 1, 0.0, &mut out_no, &mut init_no, &mut best_no, &opts_no
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    80, 1364, 1, sr, 0, 1, 0.0, &mut out_yes, &mut init_yes, &mut best_yes, &opts_yes
                ),
                0
            );
        }
        assert!(
            best_yes < best_no * 0.85,
            "onset alignment should substantially lower loss on 15ms zero-padded reference (unaligned={best_no}, aligned={best_yes})"
        );
    }

    #[test]
    fn test_generate_analytical_seeds_valid_and_diverse() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome::default();
        target_g.ad = 0x17;
        target_g.sr = 0xB6;
        target_g.wt_wave[0] = 0x41;
        target_g.pt_init = 0x0380;

        let (wav, peak) = renderer.synthesize_genome(&target_g, 60, 0.70, 0.8, 1, None, true);
        let feat = compute_audio_features(&wav, sr, 60, Some(0.70), peak);
        let seed_g = SidGenome::default();
        let seeds = crate::autotune::generate_analytical_seeds(&seed_g, &[feat], 1);

        assert!(seeds.len() >= 6, "expected at least 6 analytical seeds, got {}", seeds.len());
        let mut unique_waves = std::collections::HashSet::new();
        let mut unique_pws = std::collections::HashSet::new();
        for g in &seeds {
            assert!(g.wt_len >= 1 && g.wt_len <= 16);
            assert!(((g.ad >> 4) & 0x0F) <= 11);
            assert!(g.pt_init >= 0x0200 && g.pt_init <= 0x08C0, "pt_init out of range: 0x{:04X}", g.pt_init);
            unique_waves.insert(g.wt_wave[0]);
            unique_pws.insert(g.pt_init);
        }
        assert!(unique_waves.len() >= 4, "expected >= 4 distinct waveforms in analytical seeds");
        assert!(unique_pws.len() >= 2, "expected >= 2 distinct pulse widths in analytical seeds");
    }

    #[test]
    fn test_coordinate_descent_polish_monotonic_and_deterministic() {
        let sr = 22050u32;
        let gate = 0.50f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut target_g = SidGenome::default();
        target_g.ad = 0x16;
        target_g.sr = 0xB5;
        target_g.wt_wave[0] = 0x41;
        target_g.pt_init = 0x0340;
        target_g.pt_lfo_ticks = 24;
        target_g.pt_lfo_speed = 8;

        let (ref_wav, ref_peak) = renderer.synthesize_genome(&target_g, 60, gate as f64, 0.8, 1, None, true);
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(gate as f64), ref_peak);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };

        let mut bad_seed = SidGenome::default();
        bad_seed.ad = 0x5A;
        bad_seed.sr = 0x3C;
        bad_seed.wt_wave[0] = 0x41;
        bad_seed.pt_init = 0x0780;

        let opts_no_cp = SearchOptions {
            max_wt_rows: 8,
            allow_wt_loop: 1,
            enable_analytical_seeds: 1,
            population: 8,
            restarts: 2,
            parallel_restarts: 1,
            sweep_counts_in_budget: 0,
            ..SearchOptions::default()
        };
        let opts_cp = SearchOptions {
            enable_coord_polish: 1,
            ..opts_no_cp
        };

        let (_, best_no_cp, _) = optimize_instrument_sa_ex(
            &[sample], &[ref_feat.clone()], &bad_seed, None, 60, 777, 1, 1, 0.0, &renderer, &opts_no_cp,
        );

        let pool1 = rayon::ThreadPoolBuilder::new().num_threads(1).build().unwrap();
        let pool16 = rayon::ThreadPoolBuilder::new().num_threads(16).build().unwrap();

        let (init1, best1, g1) = pool1.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat.clone()], &bad_seed, None, 60, 777, 1, 1, 0.0, &renderer, &opts_cp,
            )
        });
        let (init16, best16, g16) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat], &bad_seed, None, 60, 777, 1, 1, 0.0, &renderer, &opts_cp,
            )
        });

        assert!(best1 <= best_no_cp + 1e-7, "coord polish must match or improve loss ({best1} vs {best_no_cp})");
        assert!(best1 <= init1);
        assert_eq!(init1.to_bits(), init16.to_bits());
        assert_eq!(best1.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16));
    }

    #[test]
    fn test_search_options_backwards_compat_smaller_struct_size() {
        #[repr(C)]
        struct OldSearchOptions16 {
            struct_size: u32,
            max_wt_rows: u8,
            allow_wt_loop: u8,
            allow_noise_chiff_crisp: u8,
            enable_cmd_setad_setsr: u8,
            enable_cmd_porta: u8,
            enable_wave_alternation: u8,
            wildcard_pct: u8,
            restarts: u8,
            population: u8,
            parallel_restarts: u8,
            sweep_counts_in_budget: u8,
            polish_pct: u8,
        }
        #[repr(C)]
        struct OldSearchOptions20 {
            struct_size: u32,
            max_wt_rows: u8,
            allow_wt_loop: u8,
            allow_noise_chiff_crisp: u8,
            enable_cmd_setad_setsr: u8,
            enable_cmd_porta: u8,
            enable_wave_alternation: u8,
            wildcard_pct: u8,
            restarts: u8,
            population: u8,
            parallel_restarts: u8,
            sweep_counts_in_budget: u8,
            polish_pct: u8,
            enable_onset_align: u8,
            enable_analytical_seeds: u8,
            enable_coord_polish: u8,
            _trailing_pad_poison: u8,
        }
        assert_eq!(std::mem::size_of::<OldSearchOptions16>(), 16);
        assert_eq!(std::mem::size_of::<OldSearchOptions20>(), 20);
        assert_eq!(std::mem::size_of::<SearchOptions>(), 28);

        let sr = 22050u32;
        let gate = 0.70f32;
        let wav = render_fallback_probe(&[0], 60, gate, gate + 0.25, sr, false);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let seed_g = SidGenome {
            ad: 0x19,
            sr: 0xA8,
            wt_len: 2,
            wt_wave: [0x41, 0x21, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            ..SidGenome::default()
        };
        let old_opts = OldSearchOptions16 {
            struct_size: 16,
            max_wt_rows: 5,
            allow_wt_loop: 0,
            allow_noise_chiff_crisp: 0,
            enable_cmd_setad_setsr: 0,
            enable_cmd_porta: 0,
            enable_wave_alternation: 0,
            wildcard_pct: 0,
            restarts: 3,
            population: 1,
            parallel_restarts: 0,
            sweep_counts_in_budget: 1,
            polish_pct: 25,
        };
        let old_opts_20 = OldSearchOptions20 {
            struct_size: 20,
            max_wt_rows: 5,
            allow_wt_loop: 0,
            allow_noise_chiff_crisp: 0,
            enable_cmd_setad_setsr: 0,
            enable_cmd_porta: 0,
            enable_wave_alternation: 0,
            wildcard_pct: 0,
            restarts: 3,
            population: 1,
            parallel_restarts: 0,
            sweep_counts_in_budget: 1,
            polish_pct: 25,
            enable_onset_align: 0,
            enable_analytical_seeds: 0,
            enable_coord_polish: 0,
            _trailing_pad_poison: 0xA5,
        };

        let ptrs = [wav.as_ptr()];
        let lens = [wav.len()];
        let mut g_null = SidGenome::default();
        let mut g_old = SidGenome::default();
        let mut g_old20 = SidGenome::default();
        let mut init_null = 0.0f32;
        let mut best_null = 0.0f32;
        let mut init_old = 0.0f32;
        let mut best_old = 0.0f32;
        let mut init_old20 = 0.0f32;
        let mut best_old20 = 0.0f32;

        unsafe {
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_null, &mut init_null, &mut best_null, std::ptr::null()
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_old, &mut init_old, &mut best_old,
                    &old_opts as *const OldSearchOptions16 as *const SearchOptions
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_old20, &mut init_old20, &mut best_old20,
                    &old_opts_20 as *const OldSearchOptions20 as *const SearchOptions
                ),
                0
            );
        }
        assert_eq!(init_null.to_bits(), init_old.to_bits());
        assert_eq!(best_null.to_bits(), best_old.to_bits());
        assert_eq!(genome_to_hex(&g_null), genome_to_hex(&g_old));
        assert_eq!(init_null.to_bits(), init_old20.to_bits());
        assert_eq!(best_null.to_bits(), best_old20.to_bits());
        assert_eq!(genome_to_hex(&g_null), genome_to_hex(&g_old20));
    }

    #[test]
    fn test_aa_decimation_dc_gain_and_cross_rate_hf_consistency() {
        use crate::resid_fp::SidFpSingleVoice;

        // 1. Low-frequency amplitude (DC gain = 1.0) on SidFpSingleVoice & FastGt2SidRenderer
        let mut sid_box = SidFpSingleVoice::new_ex(false, 24000, false);
        let mut sid_aa = SidFpSingleVoice::new_ex(false, 24000, true);
        for s in [&mut sid_box, &mut sid_aa] {
            s.env.write_attack_decay(0x00);
            s.env.write_sustain_release(0xF0);
            s.wave.write_freq(1800); // ~105 Hz
            s.write_control(0x11);   // Triangle
        }
        let mut sum_box = 0.0f64;
        let mut sum_aa = 0.0f64;
        let n_samp = 4800usize;
        for _ in 0..n_samp {
            let vb = sid_box.render_sample(false) as f64;
            let va = sid_aa.render_sample(false) as f64;
            sum_box += vb * vb;
            sum_aa += va * va;
        }
        let rms_box = (sum_box / n_samp as f64).sqrt();
        let rms_aa = (sum_aa / n_samp as f64).sqrt();
        let gain_diff_db = (20.0 * (rms_aa / rms_box.max(1e-9)).log10()).abs();
        assert!(
            gain_diff_db < 0.5,
            "AA decimator low-freq RMS should match boxcar within <0.5 dB (diff={gain_diff_db:.3} dB)"
        );

        // Verify reset() zeroes AA filter state cleanly
        sid_aa.reset();
        let after_reset = sid_aa.render_sample(false).abs();
        assert!(after_reset < 1e-4, "expected near-zero after reset, got {after_reset}");

        // 2. Cross-rate discrepancy (24 kHz vs 48 kHz) on 8580 sawtooth (0x21) & pulse (0x41)
        let r24 = FastGt2SidRenderer::new(24000, false, 1);
        let r48 = FastGt2SidRenderer::new(48000, false, 1);

        for &wave in &[0x21u8, 0x41u8] {
            let mut g = SidGenome::default();
            g.ad = 0x09;
            g.sr = 0xE8;
            g.wt_len = 1;
            g.wt_wave[0] = wave;
            g.pt_init = 0x0380;
            g.pt_lfo_speed = 0;

            let (w24_box, p24_box) = r24.synthesize_genome_ex(&g, 72, 0.50, 1.0, 1, None, true, false);
            let (w48_box, p48_box) = r48.synthesize_genome_ex(&g, 72, 0.50, 1.0, 1, None, true, false);
            let f24_box = compute_audio_features(&w24_box, 24000, 72, Some(0.50), p24_box);
            let f48_box = compute_audio_features(&w48_box, 48000, 72, Some(0.50), p48_box);
            let loss_box = compute_patch_loss(&[f48_box.clone()], &[f24_box.clone()], &g, &[1.0], 0.0);

            let (w24_aa, p24_aa) = r24.synthesize_genome_ex(&g, 72, 0.50, 1.0, 1, None, true, true);
            let (w48_aa, p48_aa) = r48.synthesize_genome_ex(&g, 72, 0.50, 1.0, 1, None, true, true);
            let f24_aa = compute_audio_features(&w24_aa, 24000, 72, Some(0.50), p24_aa);
            let f48_aa = compute_audio_features(&w48_aa, 48000, 72, Some(0.50), p48_aa);
            let loss_aa = compute_patch_loss(&[f48_aa.clone()], &[f24_aa.clone()], &g, &[1.0], 0.0);

            let erb22_diff_box = (f48_box.sust_erb[22] - f24_box.sust_erb[22]).abs();
            let erb22_diff_aa = (f48_aa.sust_erb[22] - f24_aa.sust_erb[22]).abs();
            let erb23_diff_box = (f48_box.sust_erb[23] - f24_box.sust_erb[23]).abs();
            let erb23_diff_aa = (f48_aa.sust_erb[23] - f24_aa.sust_erb[23]).abs();
            let hf_err_box: f32 = (18..24).map(|b| (f48_box.sust_erb[b] - f24_box.sust_erb[b]).abs()).sum::<f32>() / 6.0;
            let hf_err_aa: f32 = (18..24).map(|b| (f48_aa.sust_erb[b] - f24_aa.sust_erb[b]).abs()).sum::<f32>() / 6.0;
            println!(
                "wave=0x{wave:02X}: box(loss={loss_box:.4}, erb22={erb22_diff_box:.4}, erb23={erb23_diff_box:.4}, hf={hf_err_box:.4}, ih24={:.4}, ih48={:.4}, sc24={:.3}, sc48={:.3}, pf24={:.4}, pf48={:.4}) | AA(loss={loss_aa:.4}, erb22={erb22_diff_aa:.4}, erb23={erb23_diff_aa:.4}, hf={hf_err_aa:.4}, ih24={:.4}, ih48={:.4}, sc24={:.3}, sc48={:.3}, pf24={:.4}, pf48={:.4})",
                f24_box.interharm_ratio, f48_box.interharm_ratio, f24_box.sust_centroid, f48_box.sust_centroid, f24_box.onset_post_flux_rms, f48_box.onset_post_flux_rms,
                f24_aa.interharm_ratio, f48_aa.interharm_ratio, f24_aa.sust_centroid, f48_aa.sust_centroid, f24_aa.onset_post_flux_rms, f48_aa.onset_post_flux_rms,
            );
            assert!(
                hf_err_aa < hf_err_box * 0.50,
                "AA decimation should strongly reduce cross-rate 24k vs 48k HF discrepancy for 0x{wave:02X} (box={hf_err_box:.4}, aa={hf_err_aa:.4})"
            );
        }
    }

    #[test]
    fn test_two_stage_48k_polish_deterministic_and_monotonic() {
        let sr = 48000u32;
        let gate = 0.50f32;
        let renderer48 = FastGt2SidRenderer::new(sr, false, 1);

        let mut target_g = SidGenome::default();
        target_g.ad = 0x16;
        target_g.sr = 0xB5;
        target_g.wt_wave[0] = 0x41;
        target_g.pt_init = 0x0360;
        target_g.pt_lfo_ticks = 24;
        target_g.pt_lfo_speed = 6;

        let (ref_wav, _) = renderer48.synthesize_genome_ex(&target_g, 60, gate as f64, 0.8, 1, None, true, true);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };

        let mut bad_seed = SidGenome::default();
        bad_seed.ad = 0x49;
        bad_seed.sr = 0x5A;
        bad_seed.wt_wave[0] = 0x11;
        bad_seed.pt_init = 0x0740;

        let opts_48k = SearchOptions {
            max_wt_rows: 8,
            allow_wt_loop: 1,
            enable_analytical_seeds: 1,
            enable_coord_polish: 1,
            enable_aa_decimation: 1,
            enable_48k_polish: 1,
            population: 8,
            restarts: 2,
            parallel_restarts: 1,
            sweep_counts_in_budget: 0,
            ..SearchOptions::default()
        };

        let lens = [ref_wav.len()];

        let pool1 = rayon::ThreadPoolBuilder::new().num_threads(1).build().unwrap();
        let pool16 = rayon::ThreadPoolBuilder::new().num_threads(16).build().unwrap();

        let mut g1 = SidGenome::default();
        let mut init1 = 0.0f32;
        let mut best1 = 0.0f32;
        let mut g16 = SidGenome::default();
        let mut init16 = 0.0f32;
        let mut best16 = 0.0f32;

        pool1.install(|| unsafe {
            let ptrs = [ref_wav.as_ptr()];
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &bad_seed, std::ptr::null(),
                    80, 2026, 1, sr, 0, 1, 0.0, &mut g1, &mut init1, &mut best1, &opts_48k
                ),
                0
            );
        });
        pool16.install(|| unsafe {
            let ptrs = [ref_wav.as_ptr()];
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &bad_seed, std::ptr::null(),
                    80, 2026, 1, sr, 0, 1, 0.0, &mut g16, &mut init16, &mut best16, &opts_48k
                ),
                0
            );
        });

        assert_eq!(init1.to_bits(), init16.to_bits(), "48k 2-stage init_loss determinism");
        assert_eq!(best1.to_bits(), best16.to_bits(), "48k 2-stage best_loss determinism");
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16), "48k 2-stage genome determinism");
        assert!(best1 <= init1, "48k 2-stage polish must improve or preserve init_loss ({best1} <= {init1})");
        assert!(best1 < init1 * 0.5, "expected strong improvement on 48k AA target ({init1} -> {best1})");
    }

    #[test]
    fn test_anti_click_and_p95_envelope_penalizes_spiky_sustain() {
        let sr = 48000u32;
        let gate = 0.70f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_smooth = SidGenome::default();
        g_smooth.ad = 0x50;
        g_smooth.sr = 0xCC;
        g_smooth.pt_init = 0x0760;
        g_smooth.wt_len = 1;
        g_smooth.wt_wave[0] = 0x51;

        let mut g_spiky = g_smooth;
        g_spiky.wt_len = 5;
        g_spiky.wt_wave[..5].copy_from_slice(&[0x51, 0x07, 0x41, 0x01, 0x51]);
        g_spiky.wt_note[..5].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x80]);

        let ref_wav = render_fallback_probe(&[40], 60, gate, gate + 0.25, sr, false);
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(gate as f64), 1.0);

        let (w_smooth, ep_smooth) = renderer.synthesize_genome(&g_smooth, 60, gate as f64, 0.8, 1, None, true);
        let (w_spiky, ep_spiky) = renderer.synthesize_genome(&g_spiky, 60, gate as f64, 0.8, 1, None, true);

        let f_smooth = compute_audio_features(&w_smooth, sr, 60, Some(gate as f64), ep_smooth);
        let f_spiky = compute_audio_features(&w_spiky, sr, 60, Some(gate as f64), ep_spiky);

        let loss_smooth = compute_patch_loss(&[ref_feat.clone()], &[f_smooth.clone()], &g_smooth, &[0.8], 0.0);
        let loss_spiky = compute_patch_loss(&[ref_feat], &[f_spiky.clone()], &g_spiky, &[0.8], 0.0);

        assert!(
            f_spiky.max_interior_spike > f_smooth.max_interior_spike + 0.10,
            "expected spiky sustain to trigger max_interior_spike ({:.3} vs smooth {:.3})",
            f_spiky.max_interior_spike, f_smooth.max_interior_spike
        );
        assert!(
            loss_spiky > loss_smooth + 0.15,
            "expected anti-click guard to strongly penalize 1-tick 0x41 glitch (spiky={loss_spiky:.4} vs smooth={loss_smooth:.4})"
        );
    }

    #[test]
    fn test_wt_invariants_delay_merge_loop_cmd_and_no_setsr_wrap() {
        use crate::autotune::mutate_genome_ex;
        use rand::rngs::SmallRng;
        use rand::SeedableRng;

        let renderer = FastGt2SidRenderer::new(48000, false, 1);

        // 1. Consecutive delays 0x04 + 0x08 collapse cleanly into 0x0C, and loop covering 0xF5/0xF6 is cleared.
        let mut g = SidGenome::default();
        g.sr = 0xAA;
        g.wt_len = 5;
        g.wt_loop = 1;
        g.wt_wave[..5].copy_from_slice(&[0x41, 0x04, 0x08, 0xF6, 0x11]);
        g.wt_note[..5].copy_from_slice(&[0x00, 0x80, 0x80, 0x96, 0x80]);

        let opts = SearchOptions {
            max_wt_rows: 16,
            enable_cmd_setad_setsr: 1,
            allow_wt_loop: 1,
            ..SearchOptions::default()
        };
        let mut rng = SmallRng::seed_from_u64(42);
        for _ in 0..40 {
            let m = mutate_genome_ex(&g, &mut rng, 0.3, 1, &opts);
            let n = (m.wt_len as usize).min(16);
            for i in 0..n.saturating_sub(1) {
                if (0x01..=0x0F).contains(&m.wt_wave[i]) && (0x01..=0x0F).contains(&m.wt_wave[i + 1]) {
                    assert_ne!(m.wt_note[i + 1], 0x80, "consecutive pure delays should be merged: {:?}", &m.wt_wave[..n]);
                }
            }
            if m.wt_loop >= 0 {
                for i in (m.wt_loop as usize)..n {
                    assert!(m.wt_wave[i] != 0xF5 && m.wt_wave[i] != 0xF6, "loop includes 0xF5/0xF6");
                }
            }
        }

        // 2. Verify clamped 0xF6 at sr=0xAA never wraps to silence at velocity_dyn=0.50 (unlike unsafe s_cmd=9).
        let mut g_safe = SidGenome::default();
        g_safe.ad = 0x14;
        g_safe.sr = 0xAA;
        g_safe.wt_len = 3;
        g_safe.wt_wave[..3].copy_from_slice(&[0x41, 0x0C, 0xF6]);
        g_safe.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x46]); // safe s_cmd=4 <= min_s_floor=4
        let (wav_safe, _) = renderer.synthesize_genome(&g_safe, 60, 0.70, 0.50, 1, None, true);
        let tail = &wav_safe[(48000 * 55 / 100)..(48000 * 68 / 100)];
        let tail_rms = (tail.iter().map(|&x| x * x).sum::<f32>() / tail.len() as f32).sqrt();
        assert!(tail_rms > 0.05, "safe 0xF6 sustain wrapped/silenced at low velocity (tail_rms={tail_rms})");
    }

    #[test]
    fn test_organic_late_vibrato_and_early_decay_loss() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // 1. Steady-pitch decaying piano target vs adding late vibrato (`vib_delay=30`, `vib_shift=3`)
        let mut g_flat = SidGenome::default();
        g_flat.ad = 0x16;
        g_flat.sr = 0x46;
        g_flat.wt_len = 1;
        g_flat.wt_wave[0] = 0x11;

        let mut g_late_vib = g_flat;
        g_late_vib.has_vib = 1;
        g_late_vib.vibdelay = 30;
        g_late_vib.vib_cmp = 8;
        g_late_vib.vib_shift = 3;

        let (w_ref_flat, ep_rf) = renderer.synthesize_genome(&g_flat, 60, gate as f64, 0.8, 1, None, true);
        let f_ref_flat = compute_audio_features(&w_ref_flat, sr, 60, Some(gate as f64), ep_rf);
        let (w_cand_vib, ep_cv) = renderer.synthesize_genome(&g_late_vib, 60, gate as f64, 0.8, 1, None, true);
        let f_cand_vib = compute_audio_features(&w_cand_vib, sr, 60, Some(gate as f64), ep_cv);

        assert!(
            f_cand_vib.max_win_vib_cents > f_ref_flat.max_win_vib_cents + 10.0,
            "sliding-window vibrato should detect late 0.60s vibrato ({:.1} vs {:.1})",
            f_cand_vib.max_win_vib_cents, f_ref_flat.max_win_vib_cents
        );
        let loss_flat_on_flat = compute_patch_loss(&[f_ref_flat.clone()], &[f_ref_flat.clone()], &g_flat, &[0.8], 0.0);
        let loss_latevib_on_flat = compute_patch_loss(&[f_ref_flat.clone()], &[f_cand_vib.clone()], &g_late_vib, &[0.8], 0.0);
        assert!(
            loss_latevib_on_flat > loss_flat_on_flat + 0.10,
            "steady target must naturally penalize unwanted late vibrato (late_vib={loss_latevib_on_flat:.4} vs flat={loss_flat_on_flat:.4})"
        );

        // On a vibrato reference, matching vibrato beats flat naturally
        let loss_flat_on_vib = compute_patch_loss(&[f_cand_vib.clone()], &[f_ref_flat], &g_flat, &[0.8], 0.0);
        let loss_latevib_on_vib = compute_patch_loss(&[f_cand_vib.clone()], &[f_cand_vib], &g_late_vib, &[0.8], 0.0);
        assert!(
            loss_latevib_on_vib < loss_flat_on_vib - 0.05,
            "vibrato target must naturally prefer matching vibrato (vib={loss_latevib_on_vib:.4} vs flat={loss_flat_on_vib:.4})"
        );

        // 2. Early attack-decay curve: exponential drop beats a 250 ms flat sustain plateau
        let mut g_plateau = SidGenome::default();
        g_plateau.ad = 0x12;
        g_plateau.sr = 0xA5;
        g_plateau.wt_len = 3;
        g_plateau.wt_wave[..3].copy_from_slice(&[0x11, 0x0C, 0xF6]);
        g_plateau.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x19]);

        let mut g_exp = SidGenome::default();
        g_exp.ad = 0x17;
        g_exp.sr = 0x26;
        g_exp.wt_len = 1;
        g_exp.wt_wave[0] = 0x11;

        let (w_exp, ep_e) = renderer.synthesize_genome(&g_exp, 60, gate as f64, 0.8, 1, None, true);
        let f_exp = compute_audio_features(&w_exp, sr, 60, Some(gate as f64), ep_e);
        let (w_plat, ep_p) = renderer.synthesize_genome(&g_plateau, 60, gate as f64, 0.8, 1, None, true);
        let f_plat = compute_audio_features(&w_plat, sr, 60, Some(gate as f64), ep_p);

        let l_plat_vs_exp = compute_patch_loss(&[f_exp.clone()], &[f_plat], &g_plateau, &[0.8], 0.0);
        assert!(l_plat_vs_exp > 0.15, "flat plateau must score poorly against decaying envelope ({l_plat_vs_exp:.4})");
    }

    #[test]
    fn test_refine_instrument_variants_preferred_filter_and_ringmod() {
        assert_eq!(std::mem::size_of::<InstrumentVariantsResult>(), 252);
        let sr = 48000u32;
        let gate = 0.70f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let opts = SearchOptions {
            enable_aa_decimation: 1,
            enable_coord_polish: 1,
            enable_onset_align: 1,
            ..SearchOptions::default()
        };

        // 1. LP-filtered Saw reference -> dry triangle winner should upgrade via filtered saw candidate
        let mut target_g = SidGenome::default();
        target_g.ad = 0x26;
        target_g.sr = 0xA6;
        target_g.wt_len = 1;
        target_g.wt_wave[0] = 0x21;
        let target_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x44,
            filt_res: 3,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };
        let (ref_wav, _) = renderer.synthesize_genome_ex(&target_g, 60, gate as f64, 0.8, 1, Some(&target_f), true, true);
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(gate as f64), 1.0);

        let mut dry_winner = target_g;
        dry_winner.wt_wave[0] = 0x11; // un-filtered triangle dry approximation
        let var_res = refine_instrument_variants_ex(&dry_winner, &[sample], &[ref_feat], 1, 0.0, &renderer, &opts);
        assert_eq!(var_res.has_filtered_1v, 1, "expected preferred_filter to beat dry triangle ({} vs {})", var_res.filtered_1v_loss, var_res.dry_1v_loss);
        assert!(var_res.filtered_1v_loss < var_res.dry_1v_loss - 0.015);
        assert_eq!(var_res.filtered_1v_filter.filt_enabled, 1);

        // 2. Ringmod 0x15 bell target -> refine_instrument_variants_ex discovers 2v Ringmod variant
        let mut rm_target = SidGenome::default();
        rm_target.ad = 0x09;
        rm_target.sr = 0x25;
        rm_target.wt_len = 1;
        rm_target.wt_wave[0] = 0x15;
        rm_target.ring_mod_ratio = 2.0f32.powf(7.0 / 12.0);
        let (rm_wav, _) = renderer.synthesize_genome_ex(&rm_target, 60, gate as f64, 0.8, 1, None, true, true);
        let rm_feat = compute_audio_features(&rm_wav, sr, 60, Some(gate as f64), 1.0);
        let var_rm = refine_instrument_variants_ex(&dry_winner, &[sample], &[rm_feat], 1, 0.0, &renderer, &opts);
        assert_eq!(var_rm.has_2v, 1, "expected 2v variant for Ringmod target");
        assert_eq!(var_rm.v2_is_ringmod, 1, "expected Track A Ringmod/Sync to win for bell target");
        assert!(var_rm.v2_loss < var_rm.dry_1v_loss - 0.02);
    }

    #[test]
    fn test_violin_midnote_wave_switch_click_rejected() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Smooth Pulse Violin reference (bow attack + vibrato, zero mid-note waveform switch)
        let mut g_clean = SidGenome::default();
        g_clean.ad = 0x8F;
        g_clean.sr = 0x36;
        g_clean.pt_init = 0x0580;
        g_clean.has_vib = 1;
        g_clean.vibdelay = 0;
        g_clean.vib_cmp = 4;
        g_clean.vib_shift = 4;
        g_clean.wt_len = 1;
        g_clean.wt_wave[0] = 0x41;

        // v3-style 1-tick Saw+Pulse (0x61) glitch inside sustain: 41 -> delay 4 -> 41 -> delay 10 -> 61 -> 41
        let mut g_click = g_clean;
        g_click.wt_len = 6;
        g_click.wt_wave[..6].copy_from_slice(&[0x41, 0x04, 0x41, 0x0A, 0x61, 0x41]);
        g_click.wt_note[..6].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x00, 0x00]);

        let (w_ref, ep_r) = renderer.synthesize_genome_ex(&g_clean, 60, gate as f64, 0.8, 1, None, true, true);
        let f_ref = compute_audio_features(&w_ref, sr, 60, Some(gate as f64), ep_r);
        let (w_clk, ep_c) = renderer.synthesize_genome_ex(&g_click, 60, gate as f64, 0.8, 1, None, true, true);
        let f_clk = compute_audio_features(&w_clk, sr, 60, Some(gate as f64), ep_c);

        assert!(
            f_clk.max_interior_hf_erb_burst > f_ref.max_interior_hf_erb_burst + 0.02
                || f_clk.max_interior_hf_burst > f_ref.max_interior_hf_burst + 0.15,
            "1-tick 0x41->0x61->0x41 switch should elevate interior HF burst/ERB spike (erb_burst={:.4} vs {:.4}, hf_burst={:.4} vs {:.4})",
            f_clk.max_interior_hf_erb_burst, f_ref.max_interior_hf_erb_burst,
            f_clk.max_interior_hf_burst, f_ref.max_interior_hf_burst
        );
        let loss_clean = compute_patch_loss(&[f_ref.clone()], &[f_ref], &g_clean, &[0.8], 0.0);
        let loss_click = compute_patch_loss(&[compute_audio_features(&w_ref, sr, 60, Some(gate as f64), ep_r)], &[f_clk], &g_click, &[0.8], 0.0);
        assert!(
            loss_click > loss_clean + 0.10,
            "clean violin must decisively beat 1-tick 0x61 click (clean={loss_clean:.4} vs click={loss_click:.4})"
        );
    }

    #[test]
    fn test_bell_log_db_tail_and_2v_ringmod_discovery() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let opts = SearchOptions {
            enable_aa_decimation: 1,
            enable_coord_polish: 1,
            enable_onset_align: 1,
            ..SearchOptions::default()
        };

        // Long-ringing metallic 0x15 Ringmod bell target (octave + fifth ratio)
        let mut bell_ref_g = SidGenome::default();
        bell_ref_g.ad = 0x0A;
        bell_ref_g.sr = 0x2A;
        bell_ref_g.wt_len = 1;
        bell_ref_g.wt_wave[0] = 0x15;
        bell_ref_g.wt_note[0] = 0x0C;
        bell_ref_g.ring_mod_ratio = 2.0f32.powf(7.0 / 12.0);
        let (bell_wav, _) = renderer.synthesize_genome_ex(&bell_ref_g, 60, gate as f64, 0.8, 1, None, true, true);
        let bell_feat = compute_audio_features(&bell_wav, sr, 60, Some(gate as f64), 1.0);

        // Prematurely dying dry patch (D=4, F6:09 -> dead silent at ~0.45s like v3 prog 14)
        let mut short_dry = SidGenome::default();
        short_dry.ad = 0x14;
        short_dry.sr = 0xC9;
        short_dry.wt_len = 3;
        short_dry.wt_wave[..3].copy_from_slice(&[0x51, 0x0D, 0xF6]);
        short_dry.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x09]);
        let (short_wav, ep_s) = renderer.synthesize_genome_ex(&short_dry, 60, gate as f64, 0.8, 1, None, true, true);
        let short_feat = compute_audio_features(&short_wav, sr, 60, Some(gate as f64), ep_s);
        let short_loss = compute_patch_loss(&[bell_feat.clone()], &[short_feat], &short_dry, &[0.8], 0.0);
        assert!(short_loss > 0.60, "prematurely cut-off bell must have high loss due to log-dB tail deficit ({short_loss:.4})");

        let var_res = refine_instrument_variants_ex(&short_dry, &[sample], &[bell_feat], 1, 0.0, &renderer, &opts);
        assert_eq!(var_res.has_2v, 1, "expected 2v Ringmod bell discovery even from short-decay dry winner");
        assert_eq!(var_res.v2_is_ringmod, 1);
        assert!(var_res.v2_loss < var_res.dry_1v_loss - 0.15, "2v RM loss ({:.4}) should strongly beat short dry ({:.4})", var_res.v2_loss, var_res.dry_1v_loss);
    }

    #[test]
    fn test_hard_sync_keeps_fundamental_pitch_locked_and_penalizes_detune() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Hard Sync (0x13) with rm_ratio=1.382 at C4 (midi 60 -> 261.63 Hz):
        // With mod_wave=f0 and carrier=f0*1.382, fundamental periodicity MUST stay anchored at C4 (<= 0.5 st).
        let mut g_sync = SidGenome::default();
        g_sync.ad = 0x0A;
        g_sync.sr = 0x8A;
        g_sync.wt_len = 1;
        g_sync.wt_wave[0] = 0x13;
        g_sync.wt_note[0] = 0x00;
        g_sync.ring_mod_ratio = 1.382;
        let (w_sync, ep_s) = renderer.synthesize_genome_ex(&g_sync, 60, gate as f64, 0.8, 1, None, true, true);
        let f_sync = compute_audio_features(&w_sync, sr, 60, Some(gate as f64), ep_s);
        let chroma_err_sync = (f_sync.tonal_pitch_st.rem_euclid(12.0))
            .min(12.0 - f_sync.tonal_pitch_st.rem_euclid(12.0));
        assert!(
            chroma_err_sync <= 0.50,
            "Hard-Sync 0x13 with ratio=1.382 must stay pitch-locked to C4 chroma (tonal_pitch_st={:.2}, err={:.2})",
            f_sync.tonal_pitch_st, chroma_err_sync
        );

        // Verify organic chroma pitch penalty rejects an out-of-key +5.6 st shifted tone against C4 ref
        let mut g_c4 = SidGenome::default();
        g_c4.ad = 0x0A;
        g_c4.sr = 0x8A;
        g_c4.wt_len = 1;
        g_c4.wt_wave[0] = 0x11;
        let (w_c4, ep_c4) = renderer.synthesize_genome_ex(&g_c4, 60, gate as f64, 0.8, 1, None, true, true);
        let f_c4 = compute_audio_features(&w_c4, sr, 60, Some(gate as f64), ep_c4);
        let (w_fs4, ep_fs4) = renderer.synthesize_genome_ex(&g_c4, 66, gate as f64, 0.8, 1, None, true, true);
        let f_fs4 = compute_audio_features(&w_fs4, sr, 60, Some(gate as f64), ep_fs4);
        let l_in_tune = compute_patch_loss(&[f_c4.clone()], &[f_c4.clone()], &g_c4, &[0.8], 0.0);
        let l_detuned = compute_patch_loss(&[f_c4], &[f_fs4], &g_c4, &[0.8], 0.0);
        assert!(
            l_detuned > l_in_tune + 0.50,
            "tritone-shifted tone must incur strong organic chroma pitch penalty (detuned={l_detuned:.4} vs in_tune={l_in_tune:.4})"
        );
    }

    #[test]
    fn test_fast_fm_gargle_penalized_vs_slow_vibrato() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_slow = SidGenome::default();
        g_slow.ad = 0x4E;
        g_slow.sr = 0xE8;
        g_slow.wt_len = 1;
        g_slow.wt_wave[0] = 0x41;
        g_slow.has_vib = 1;
        g_slow.vibdelay = 10;
        g_slow.vib_cmp = 6; // ~4.17 Hz musical vibrato
        g_slow.vib_shift = 4;

        let mut g_gargle = g_slow;
        g_gargle.vib_cmp = 0; // ~12.5 Hz rapid FM gargle
        g_gargle.vib_shift = 2; // ±25 cents/tick

        let mut g_flat = g_slow;
        g_flat.has_vib = 0;
        g_flat.vibdelay = 0;

        let (w_slow, ep_s) = renderer.synthesize_genome_ex(&g_slow, 60, gate as f64, 0.8, 1, None, true, true);
        let f_slow = compute_audio_features(&w_slow, sr, 60, Some(gate as f64), ep_s);
        let (w_gar, ep_g) = renderer.synthesize_genome_ex(&g_gargle, 60, gate as f64, 0.8, 1, None, true, true);
        let f_gar = compute_audio_features(&w_gar, sr, 60, Some(gate as f64), ep_g);
        let (w_flat, ep_f) = renderer.synthesize_genome_ex(&g_flat, 60, gate as f64, 0.8, 1, None, true, true);
        let f_flat = compute_audio_features(&w_flat, sr, 60, Some(gate as f64), ep_f);

        assert!(
            f_gar.fast_vib_cents > f_slow.fast_vib_cents + 5.0,
            "12.5 Hz vib_cmp=2 must populate fast_vib_cents ({:.2} vs slow {:.2})",
            f_gar.fast_vib_cents, f_slow.fast_vib_cents
        );
        let l_slow_on_slow = compute_patch_loss(&[f_slow.clone()], &[f_slow.clone()], &g_slow, &[0.8], 0.0);
        let l_gar_on_slow = compute_patch_loss(&[f_slow], &[f_gar.clone()], &g_gargle, &[0.8], 0.0);
        assert!(
            l_gar_on_slow > l_slow_on_slow + 0.15,
            "12.5 Hz gargle must score worse than musical slow vibrato (gar={l_gar_on_slow:.4} vs slow={l_slow_on_slow:.4})"
        );
        let l_gar_on_flat = compute_patch_loss(&[f_flat], &[f_gar], &g_gargle, &[0.8], 0.0);
        assert!(l_gar_on_flat > 0.25, "gargle against flat target should be strongly penalized ({l_gar_on_flat:.4})");
    }

    #[test]
    fn test_full_band_erb_burst_catches_lp_filtered_pop() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let lp_1c = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x1C,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let mut g_clean = SidGenome::default();
        g_clean.ad = 0x5E;
        g_clean.sr = 0xE8;
        g_clean.wt_len = 1;
        g_clean.wt_wave[0] = 0x41;

        let mut g_pop = g_clean;
        g_pop.wt_len = 6;
        g_pop.wt_wave[..6].copy_from_slice(&[0x41, 0x04, 0x21, 0x0F, 0x61, 0x41]);
        g_pop.wt_note[..6].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x00, 0x00]);

        let (w_c, ep_c) = renderer.synthesize_genome_ex(&g_clean, 60, gate as f64, 0.8, 1, Some(&lp_1c), true, true);
        let f_c = compute_audio_features(&w_c, sr, 60, Some(gate as f64), ep_c);
        let (w_p, ep_p) = renderer.synthesize_genome_ex(&g_pop, 60, gate as f64, 0.8, 1, Some(&lp_1c), true, true);
        let f_p = compute_audio_features(&w_p, sr, 60, Some(gate as f64), ep_p);

        assert!(
            f_p.max_interior_full_erb_burst > f_c.max_interior_full_erb_burst + 0.025,
            "full-band ERB burst should catch 0.4s waveform switch even under 0x1C LP filter ({:.4} vs {:.4})",
            f_p.max_interior_full_erb_burst, f_c.max_interior_full_erb_burst
        );
        let l_c = compute_patch_loss(&[f_c.clone()], &[f_c.clone()], &g_clean, &[0.8], 0.0);
        let l_p = compute_patch_loss(&[f_c], &[f_p], &g_pop, &[0.8], 0.0);
        assert!(l_p > l_c + 0.08, "LP-filtered pop must score cleanly worse (clean={l_c:.4} vs pop={l_p:.4})");
    }

    #[test]
    fn test_continuous_chroma_vec_rewards_in_key_and_bell_partials() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_c4 = SidGenome::default();
        g_c4.ad = 0x2A;
        g_c4.sr = 0xC8;
        g_c4.wt_len = 1;
        g_c4.wt_wave[0] = 0x21;

        let mut g_c5 = g_c4;
        g_c5.wt_note[0] = 0x0C;

        let (w_c4, ep4) = renderer.synthesize_genome_ex(&g_c4, 60, gate as f64, 0.8, 1, None, true, true);
        let f_c4 = compute_audio_features(&w_c4, sr, 60, Some(gate as f64), ep4);
        let (w_c5, ep5) = renderer.synthesize_genome_ex(&g_c5, 60, gate as f64, 0.8, 1, None, true, true);
        let f_c5 = compute_audio_features(&w_c5, sr, 60, Some(gate as f64), ep5);
        let (w_fs4, epf) = renderer.synthesize_genome_ex(&g_c4, 66, gate as f64, 0.8, 1, None, true, true);
        let f_fs4 = compute_audio_features(&w_fs4, sr, 60, Some(gate as f64), epf);

        let dot_oct: f32 = f_c4.chroma_vec.iter().zip(f_c5.chroma_vec.iter()).map(|(a, b)| a * b).sum();
        let dot_tritone: f32 = f_c4.chroma_vec.iter().zip(f_fs4.chroma_vec.iter()).map(|(a, b)| a * b).sum();
        assert!(dot_oct > 0.70, "C4 and C5 should share pitch-class chroma similarity ({dot_oct:.3})");
        assert!(dot_tritone < 0.25, "C4 and F#4 must have low chroma cosine similarity ({dot_tritone:.3})");
    }

    #[test]
    fn test_time_evolving_sust_erb_distinguishes_closing_lp() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_saw = SidGenome::default();
        g_saw.ad = 0x0A;
        g_saw.sr = 0xC8;
        g_saw.wt_len = 1;
        g_saw.wt_wave[0] = 0x21;

        let f_close = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x22,
            filt_res: 2,
            filt_voice_mask: 0x07,
            filt_env_start: 0xC8,
            filt_env_ticks: 14,
            filt_env_step: -10,
            ..FilterSpec::default()
        };
        let f_static = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x90,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let (w_cl, ep_cl) = renderer.synthesize_genome_ex(&g_saw, 60, gate as f64, 0.8, 1, Some(&f_close), true, true);
        let f_cl = compute_audio_features(&w_cl, sr, 60, Some(gate as f64), ep_cl);
        let (w_st, ep_st) = renderer.synthesize_genome_ex(&g_saw, 60, gate as f64, 0.8, 1, Some(&f_static), true, true);
        let f_st = compute_audio_features(&w_st, sr, 60, Some(gate as f64), ep_st);

        assert!(
            f_cl.sust_erb_early[18] > f_cl.sust_erb_late[18] + 0.05,
            "closing LP should darken late sustain ERB relative to early sustain ({:.3} vs {:.3})",
            f_cl.sust_erb_early[18], f_cl.sust_erb_late[18]
        );
        let l_close = compute_patch_loss(&[f_cl.clone()], &[f_cl.clone()], &g_saw, &[0.8], 0.0);
        let l_static = compute_patch_loss(&[f_cl], &[f_st], &g_saw, &[0.8], 0.0);
        assert!(l_static > l_close + 0.10, "time-evolving ERB must reject static open filter ({l_static:.4} vs {l_close:.4})");
    }

    #[test]
    fn test_early_flute_02_04s_click_rejected() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_clean = SidGenome::default();
        g_clean.ad = 0x5E;
        g_clean.sr = 0xE8;
        g_clean.wt_len = 1;
        g_clean.wt_wave[0] = 0x41;

        // Exact v7 Flute click pattern: 41 at tick 0 -> 21 at tick 1 (0.02s) -> 41 at tick 2 (0.04s)
        let mut g_click = g_clean;
        g_click.wt_len = 3;
        g_click.wt_wave[..3].copy_from_slice(&[0x41, 0x21, 0x41]);

        let (w_c, ep_c) = renderer.synthesize_genome_ex(&g_clean, 60, gate as f64, 0.8, 1, None, true, true);
        let f_c = compute_audio_features(&w_c, sr, 60, Some(gate as f64), ep_c);
        let (w_k, ep_k) = renderer.synthesize_genome_ex(&g_click, 60, gate as f64, 0.8, 1, None, true, true);
        let f_k = compute_audio_features(&w_k, sr, 60, Some(gate as f64), ep_k);

        assert!(
            f_k.max_interior_full_erb_burst > f_c.max_interior_full_erb_burst + 0.02
                || f_k.max_interior_sample_click > f_c.max_interior_sample_click + 0.3,
            "early 0.02..0.04s 41->21->41 click must be visible (full_erb={:.4} vs {:.4}, sclick={:.3} vs {:.3})",
            f_k.max_interior_full_erb_burst, f_c.max_interior_full_erb_burst,
            f_k.max_interior_sample_click, f_c.max_interior_sample_click
        );
        let l_c = compute_patch_loss(&[f_c.clone()], &[f_c.clone()], &g_clean, &[0.8], 0.0);
        let l_k = compute_patch_loss(&[f_c], &[f_k], &g_click, &[0.8], 0.0);
        assert!(l_k > l_c + 0.08, "clean flute onset must beat 0.02s click (clean={l_c:.4} vs click={l_k:.4})");
    }

    #[test]
    fn test_dc_thump_and_peak_sample_click_on_wave_switch() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let lp_1c = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x1C,
            filt_res: 7,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let mut g_smooth = SidGenome::default();
        g_smooth.ad = 0x8E;
        g_smooth.sr = 0xE8;
        g_smooth.wt_len = 1;
        g_smooth.wt_wave[0] = 0x41;

        let mut g_switch = g_smooth;
        g_switch.wt_len = 7;
        g_switch.wt_wave[..7].copy_from_slice(&[0x51, 0x01, 0x21, 0x0C, 0x61, 0x41, 0x41]);
        g_switch.wt_note[..7].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x00, 0x00, 0x00]);

        let (w_s, ep_s) = renderer.synthesize_genome_ex(&g_smooth, 60, gate as f64, 0.8, 1, Some(&lp_1c), true, true);
        let f_s = compute_audio_features(&w_s, sr, 60, Some(gate as f64), ep_s);
        let (w_w, ep_w) = renderer.synthesize_genome_ex(&g_switch, 60, gate as f64, 0.8, 1, Some(&lp_1c), true, true);
        let f_w = compute_audio_features(&w_w, sr, 60, Some(gate as f64), ep_w);

        assert!(
            f_w.max_interior_dc_thump > f_s.max_interior_dc_thump + 0.005
                || f_w.max_interior_sample_click > f_s.max_interior_sample_click + 0.35
                || f_w.max_interior_spec_jump > f_s.max_interior_spec_jump + 0.05,
            "mid-note waveform switch under LP must trigger DC thump ({:.4} vs {:.4}), sample click ({:.3} vs {:.3}), or spec jump ({:.4} vs {:.4})",
            f_w.max_interior_dc_thump, f_s.max_interior_dc_thump,
            f_w.max_interior_sample_click, f_s.max_interior_sample_click,
            f_w.max_interior_spec_jump, f_s.max_interior_spec_jump
        );
        let l_s = compute_patch_loss(&[f_s.clone()], &[f_s.clone()], &g_smooth, &[0.8], 0.0);
        let l_w = compute_patch_loss(&[f_s], &[f_w], &g_switch, &[0.8], 0.0);
        assert!(l_w > l_s + 0.08, "smooth must decisively beat wave-switch thump (smooth={l_s:.4} vs switch={l_w:.4})");
    }

    #[test]
    fn test_short_low_noise_exploit_rejected_by_flatness_crest() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 36i32; // C2 = 65.41 Hz
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_tonal = SidGenome::default();
        g_tonal.ad = 0x06;
        g_tonal.sr = 0x44;
        g_tonal.pt_init = 0x0380;
        g_tonal.wt_len = 1;
        g_tonal.wt_wave[0] = 0x41;

        let mut g_noise_cheat = g_tonal;
        g_noise_cheat.wt_len = 3;
        // 00: Noise (0x81), 01: Delay 7 frames (~140 ms), 02: Pulse (0x41)
        g_noise_cheat.wt_wave[0] = 0x81;
        g_noise_cheat.wt_note[0] = 0x00;
        g_noise_cheat.wt_wave[1] = 0x07;
        g_noise_cheat.wt_note[1] = 0x80;
        g_noise_cheat.wt_wave[2] = 0x41;
        g_noise_cheat.wt_note[2] = 0x00;

        let (w_tonal, ep_tonal) = renderer.synthesize_genome_ex(&g_tonal, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_tonal = compute_audio_features(&w_tonal, sr, midi_pitch, Some(gate as f64), ep_tonal);
        let (w_cheat, ep_cheat) = renderer.synthesize_genome_ex(&g_noise_cheat, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_cheat = compute_audio_features(&w_cheat, sr, midi_pitch, Some(gate as f64), ep_cheat);

        let loss_tonal = compute_patch_loss(&[f_tonal.clone()], &[f_tonal.clone()], &g_tonal, &[0.8], 0.0);
        let loss_cheat = compute_patch_loss(&[f_tonal.clone()], &[f_cheat.clone()], &g_noise_cheat, &[0.8], 0.0);
        assert!(
            f_tonal.early_acf > f_cheat.early_acf + 0.50,
            "140ms white-noise cheat on C2 short note must collapse early_acf (tonal {:.3} vs cheat {:.3})",
            f_tonal.early_acf, f_cheat.early_acf
        );
        assert!(
            f_cheat.early_flatness > f_tonal.early_flatness && f_cheat.sust_flatness > f_tonal.sust_flatness,
            "140ms white-noise cheat on C2 short note must raise 50..10500Hz flatness (tonal {:.3}/{:.3} vs cheat {:.3}/{:.3})",
            f_tonal.early_flatness, f_tonal.sust_flatness, f_cheat.early_flatness, f_cheat.sust_flatness
        );
        assert!(
            f_tonal.sust_crest > f_cheat.sust_crest,
            "140ms white-noise cheat on C2 short note must reduce sust_crest (tonal {:.3} vs cheat {:.3})",
            f_tonal.sust_crest, f_cheat.sust_crest
        );
        assert!(
            loss_cheat > loss_tonal + 0.50,
            "noise exploit loss ({loss_cheat:.4}) must strongly exceed tonal self-loss ({loss_tonal:.4})"
        );
    }

    #[test]
    fn test_short_note_140ms_tri_to_pulse_burst_rejected() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 36i32; // C2
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_tri = SidGenome::default();
        g_tri.ad = 0x05;
        g_tri.sr = 0x85;
        g_tri.gatetimer = 0x42; // hold full 180 ms gate
        g_tri.pt_init = 0x0380;
        g_tri.wt_len = 1;
        g_tri.wt_wave[0] = 0x11;

        let mut g_burst = g_tri;
        g_burst.wt_len = 3;
        // 00: Tri (0x11), 01: Delay 7 frames (~140 ms), 02: Pulse (0x41)
        g_burst.wt_wave[0] = 0x11;
        g_burst.wt_note[0] = 0x00;
        g_burst.wt_wave[1] = 0x07;
        g_burst.wt_note[1] = 0x80;
        g_burst.wt_wave[2] = 0x41;
        g_burst.wt_note[2] = 0x00;

        let (w_tri, ep_tri) = renderer.synthesize_genome_ex(&g_tri, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_tri = compute_audio_features(&w_tri, sr, midi_pitch, Some(gate as f64), ep_tri);
        let (w_burst, ep_burst) = renderer.synthesize_genome_ex(&g_burst, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_burst = compute_audio_features(&w_burst, sr, midi_pitch, Some(gate as f64), ep_burst);

        assert!(
            f_burst.max_interior_up_erb_jump > f_tri.max_interior_up_erb_jump + 0.15,
            "t=140ms Tri->Pulse burst on short note must trigger upward mid/high ERB jump ({:.3} vs smooth {:.3})",
            f_burst.max_interior_up_erb_jump, f_tri.max_interior_up_erb_jump
        );
        let loss_tri = compute_patch_loss(&[f_tri.clone()], &[f_tri.clone()], &g_tri, &[0.8], 0.0);
        let loss_burst = compute_patch_loss(&[f_tri], &[f_burst], &g_burst, &[0.8], 0.0);
        assert!(
            loss_burst > loss_tri + 0.50,
            "mid-note Tri->Pulse burst loss ({loss_burst:.4}) must strongly exceed smooth ({loss_tri:.4})"
        );
    }

    #[test]
    fn test_short_note_release_tail_wavetable_switch_rejected() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 43i32; // G2 (matches Harpsichord [low/short])
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_smooth = SidGenome::default();
        g_smooth.ad = 0x2e;
        g_smooth.sr = 0xd6; // audible release tail past 180ms gate
        g_smooth.gatetimer = 0x42;
        g_smooth.pt_init = 0x0318;
        g_smooth.wt_len = 1;
        g_smooth.wt_wave[0] = 0x61;

        let mut g_rel_kink = g_smooth;
        g_rel_kink.wt_len = 3;
        // 00: Pulse+Saw (0x61), 01: Delay 13 frames (~260 ms, mid-release!), 02: Saw+Tri (0x31)
        g_rel_kink.wt_wave[0] = 0x61;
        g_rel_kink.wt_note[0] = 0x00;
        g_rel_kink.wt_wave[1] = 0x0d;
        g_rel_kink.wt_note[1] = 0x80;
        g_rel_kink.wt_wave[2] = 0x31;
        g_rel_kink.wt_note[2] = 0x00;

        let (w_smooth, ep_smooth) = renderer.synthesize_genome_ex(&g_smooth, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_smooth = compute_audio_features(&w_smooth, sr, midi_pitch, Some(gate as f64), ep_smooth);
        let (w_kink, ep_kink) = renderer.synthesize_genome_ex(&g_rel_kink, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_kink = compute_audio_features(&w_kink, sr, midi_pitch, Some(gate as f64), ep_kink);

        let disc_kink = f_kink.max_interior_spec_jump
            + f_kink.max_interior_up_erb_jump
            + f_kink.max_interior_full_erb_burst
            + f_kink.max_interior_step
            + f_kink.max_interior_hf_burst;
        let disc_smooth = f_smooth.max_interior_spec_jump
            + f_smooth.max_interior_up_erb_jump
            + f_smooth.max_interior_full_erb_burst
            + f_smooth.max_interior_step
            + f_smooth.max_interior_hf_burst;
        assert!(
            disc_kink > disc_smooth + 0.15,
            "t=260ms release-tail 0x61->0x31 kink on short note must trigger discontinuity guard (kink={disc_kink:.3} vs smooth={disc_smooth:.3}, spec_jump={:.3}/{:.3}, step={:.3}/{:.3}, hf_burst={:.3}/{:.3})",
            f_kink.max_interior_spec_jump, f_smooth.max_interior_spec_jump,
            f_kink.max_interior_step, f_smooth.max_interior_step,
            f_kink.max_interior_hf_burst, f_smooth.max_interior_hf_burst
        );
        let loss_smooth = compute_patch_loss(&[f_smooth.clone()], &[f_smooth.clone()], &g_smooth, &[0.8], 0.0);
        let loss_kink = compute_patch_loss(&[f_smooth], &[f_kink], &g_rel_kink, &[0.8], 0.0);
        assert!(
            loss_kink > loss_smooth + 0.20,
            "release-tail kink loss ({loss_kink:.4}) must clearly exceed smooth ({loss_smooth:.4})"
        );
    }

    #[test]
    fn test_short_note_release_vibrato_wobble_rejected() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 60i32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_steady = SidGenome::default();
        g_steady.ad = 0x09;
        g_steady.sr = 0x2A; // ringing percussive decay into release tail
        g_steady.wt_len = 1;
        g_steady.wt_wave[0] = 0x11;

        let mut g_wobble = g_steady;
        g_wobble.has_vib = 1;
        g_wobble.vibdelay = 10; // kicks in at t = 0.20s (release tail past gate_f = 9!)
        g_wobble.vib_cmp = 4;
        g_wobble.vib_shift = 4;

        let (w_steady, ep_s) = renderer.synthesize_genome_ex(&g_steady, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_steady = compute_audio_features(&w_steady, sr, midi_pitch, Some(gate as f64), ep_s);
        let (w_wobble, ep_w) = renderer.synthesize_genome_ex(&g_wobble, midi_pitch, gate as f64, 0.8, 1, None, true, true);
        let f_wobble = compute_audio_features(&w_wobble, sr, midi_pitch, Some(gate as f64), ep_w);

        assert!(
            f_wobble.max_win_vib_cents > f_steady.max_win_vib_cents + 10.0,
            "short-note release-tail VIB(del=10) wobble must be detected (wobble={:.1}c vs steady={:.1}c)",
            f_wobble.max_win_vib_cents, f_steady.max_win_vib_cents
        );
        let loss_steady = compute_patch_loss(&[f_steady.clone()], &[f_steady.clone()], &g_steady, &[0.8], 0.0);
        let loss_wobble = compute_patch_loss(&[f_steady], &[f_wobble], &g_wobble, &[0.8], 0.0);
        assert!(
            loss_wobble > loss_steady + 0.50,
            "short-note release wobble loss ({loss_wobble:.4}) must strongly exceed steady ({loss_steady:.4})"
        );
    }

    #[test]
    fn test_ffi_render_sf2_probe_vel_compat_and_dynamics() {
        let sr = 22050u32;
        let progs = [0i32];
        let n = (0.35f32 * sr as f32).round() as usize;
        let mut buf_legacy = vec![0.0f32; n];
        let mut buf_vel96 = vec![0.0f32; n];
        let mut buf_vel32 = vec![0.0f32; n];
        let mut buf_vel127 = vec![0.0f32; n];

        let sf2 = std::ffi::CString::new(r"C:\C64\SoundFonts\FluidR3_GM.sf2").unwrap();
        let path_ptr = if std::path::Path::new(r"C:\C64\SoundFonts\FluidR3_GM.sf2").exists() {
            sf2.as_ptr()
        } else {
            std::ptr::null()
        };

        let w1 = unsafe {
            chipforge_render_sf2_probe(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, buf_legacy.as_mut_ptr(), n)
        };
        let w2 = unsafe {
            chipforge_render_sf2_probe_vel(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, buf_vel96.as_mut_ptr(), n)
        };
        assert_eq!(w1, n);
        assert_eq!(w2, n);
        assert_eq!(buf_legacy, buf_vel96, "chipforge_render_sf2_probe_vel(96) must match legacy probe bit-for-bit");

        let w3 = unsafe {
            chipforge_render_sf2_probe_vel(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 32, buf_vel32.as_mut_ptr(), n)
        };
        let w4 = unsafe {
            chipforge_render_sf2_probe_vel(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 127, buf_vel127.as_mut_ptr(), n)
        };
        assert_eq!(w3, n);
        assert_eq!(w4, n);
        let rms = |xs: &[f32]| (xs.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / xs.len() as f64).sqrt();
        assert!(rms(&buf_vel127) > rms(&buf_vel32), "vel=127 RMS must exceed vel=32 RMS");
    }

    #[test]
    fn test_sync_ringmod_0x17_keeps_pitch_locked() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_17 = SidGenome::default();
        g_17.ad = 0x0A;
        g_17.sr = 0x8A;
        g_17.wt_len = 1;
        g_17.wt_wave[0] = 0x17;
        g_17.ring_mod_ratio = 2.609;

        let (w_17, ep_17) = renderer.synthesize_genome_ex(&g_17, 60, gate as f64, 0.8, 1, None, true, true);
        let f_17 = compute_audio_features(&w_17, sr, 60, Some(gate as f64), ep_17);
        let c0_c7_energy = f_17.chroma_vec[0] * f_17.chroma_vec[0] + f_17.chroma_vec[7] * f_17.chroma_vec[7];
        assert!(
            c0_c7_energy > 0.35,
            "0x17 Sync+Ringmod bell must remain pitch-anchored in key (chroma[0]={:.3}, chroma[7]={:.3})",
            f_17.chroma_vec[0], f_17.chroma_vec[7]
        );
    }

    #[test]
    fn test_ffi_refine_and_render_cross_sid_variants() {
        let sr = 22050u32;
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.30,
            velocity_dyn: 0.8,
        };
        let mut ref_g1 = SidGenome::default();
        ref_g1.ad = 0x08;
        ref_g1.sr = 0xA8;
        ref_g1.wt_len = 1;
        ref_g1.wt_wave[0] = 0x21;

        let mut ref_g2 = SidGenome::default();
        ref_g2.ad = 0x04;
        ref_g2.sr = 0x16;
        ref_g2.wt_len = 1;
        ref_g2.wt_wave[0] = 0x41;
        ref_g2.wt_note[0] = 0x0C;
        let ref_f2 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xA0,
            filt_cutoff: 0x80,
            filt_res: 5,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let genomes_in = [ref_g1, ref_g2];
        let filters_in = [FilterSpec::default(), ref_f2];
        let detunes_in = [0.0f32, 6.0f32];
        let vols_in = [15u8, 6u8];
        let req_len = unsafe {
            chipforge_render_cross_sid_note(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                std::ptr::null_mut(),
                0,
            )
        };
        assert!(req_len > 0);
        let mut ref_wav = vec![0.0f32; req_len];
        let written = unsafe {
            chipforge_render_cross_sid_note(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                ref_wav.as_mut_ptr(),
                ref_wav.len(),
            )
        };
        assert_eq!(written, req_len);

        let stereo_len = unsafe {
            chipforge_render_cross_sid_note_stereo(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                std::ptr::null_mut(),
                0,
            )
        };
        assert_eq!(stereo_len, req_len * 2);
        let mut stereo_wav = vec![0.0f32; stereo_len];
        let stereo_written = unsafe {
            chipforge_render_cross_sid_note_stereo(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                stereo_wav.as_mut_ptr(),
                stereo_wav.len(),
            )
        };
        assert_eq!(stereo_written, stereo_len);
        let lr_diff: f32 = stereo_wav
            .chunks_exact(2)
            .map(|lr| (lr[0] - lr[1]).abs())
            .sum();
        assert!(lr_diff > 1e-2, "Stereo Cross-SID output must have L/R width");

        let wav_ptrs = [ref_wav.as_ptr()];
        let wav_lens = [ref_wav.len()];
        let mut opts = SearchOptions::default();
        opts.max_inner_threads = 1;
        let mut out_res = CrossSidVariantsResult::default();
        let rc = unsafe {
            chipforge_refine_cross_sid_variants_ex(
                &ref_g1,
                std::ptr::null(),
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                &sample,
                1,
                sr,
                0,
                1,
                0.0,
                &opts,
                &mut out_res,
            )
        };
        assert_eq!(rc, 0);
        assert!(out_res.cross_2v_loss.is_finite());
        assert!(out_res.cross_3v_loss.is_finite());
        let _cuda_flag = chipforge_cuda_available();
    }

    #[test]
    fn test_stateful_sidfont_sequence_stereo_stealing_chord_and_multichip() {
        let sr = 48000u32;

        // 1-SID sustained pulse genome + filter
        let mut g_solo = SidGenome::default();
        g_solo.ad = 0x00;
        g_solo.sr = 0xF8; // full sustain, medium release
        g_solo.gatetimer = 0x02;
        g_solo.firstwave = 0xFF;
        g_solo.wt_len = 1;
        g_solo.wt_wave[0] = 0x41;
        g_solo.pt_init = 0x0480;

        let mut f_lp = FilterSpec::default();
        f_lp.filt_enabled = 1;
        f_lp.filt_mode = 0x90;
        f_lp.filt_cutoff = 0x48;
        f_lp.filt_res = 4;
        f_lp.filt_voice_mask = 0x07;

        let tier_1v = [SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            _pad: [0; 3],
        }];

        // (a) Channel 0 voice stealing / hard-restart cut-off test:
        // Compare sustained C3 (0..1.1s) vs C3 (0..1.1s) stolen at t=0.20s by short E5 (0.20..0.38s) on channel=0.
        let solo_note = [SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 1.05,
            midi_pitch: 48,
            velocity_dyn: 0.9,
            channel: 0,
            tier_index: 0,
        }];
        let stolen_notes = [
            SidSequenceNote {
                start_sec: 0.0,
                gate_sec: 1.05,
                midi_pitch: 48,
                velocity_dyn: 0.9,
                channel: 0,
                tier_index: 0,
            },
            SidSequenceNote {
                start_sec: 0.20,
                gate_sec: 0.18,
                midi_pitch: 76,
                velocity_dyn: 0.9,
                channel: 0,
                tier_index: 0,
            },
        ];
        let mut g_fast_rel = g_solo;
        g_fast_rel.sr = 0xF2; // fast release (~48ms) so note 2 ends well before 0.80s
        let req_frames = unsafe {
            chipforge_render_sidfont_sequence_stereo(
                tier_1v.as_ptr(),
                1,
                &g_fast_rel,
                &f_lp,
                &0.0,
                &15,
                1,
                stolen_notes.as_ptr(),
                stolen_notes.len(),
                1.10,
                0,
                1,
                1,
                sr,
                std::ptr::null_mut(),
                0,
            )
        };
        assert_eq!(req_frames, (1.10 * sr as f64).round() as usize);

        let mut buf_solo = vec![0.0f32; req_frames * 2];
        let mut buf_stolen = vec![0.0f32; req_frames * 2];
        unsafe {
            let w0 = chipforge_render_sidfont_sequence_stereo(
                tier_1v.as_ptr(), 1, &g_fast_rel, &f_lp, &0.0, &15, 1,
                solo_note.as_ptr(), 1, 1.10, 0, 1, 1, sr, buf_solo.as_mut_ptr(), req_frames,
            );
            let w1 = chipforge_render_sidfont_sequence_stereo(
                tier_1v.as_ptr(), 1, &g_fast_rel, &f_lp, &0.0, &15, 1,
                stolen_notes.as_ptr(), 2, 1.10, 0, 1, 1, sr, buf_stolen.as_mut_ptr(), req_frames,
            );
            assert_eq!(w0, req_frames);
            assert_eq!(w1, req_frames);
        }
        assert!(buf_stolen.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
        let rms_window = |buf: &[f32], t0: f64, t1: f64| -> f32 {
            let i0 = (t0 * sr as f64).round() as usize;
            let i1 = ((t1 * sr as f64).round() as usize).min(buf.len() / 2);
            let sq: f64 = (i0..i1).map(|i| (buf[i * 2] as f64).powi(2)).sum();
            (sq / (i1 - i0).max(1) as f64).sqrt() as f32
        };
        let solo_late = rms_window(&buf_solo, 0.80, 1.00);
        let stolen_late = rms_window(&buf_stolen, 0.80, 1.00);
        assert!(
            solo_late > 0.05 && stolen_late < 0.015,
            "Channel-0 steal must cut off Note 1 (solo_late={solo_late:.4}, stolen_late={stolen_late:.4})"
        );

        // (b) 3-note chord with channel = -1 plays simultaneously on voices 0/1/2
        let chord_notes = [
            SidSequenceNote { start_sec: 0.0, gate_sec: 0.45, midi_pitch: 60, velocity_dyn: 0.9, channel: -1, tier_index: 0 },
            SidSequenceNote { start_sec: 0.0, gate_sec: 0.45, midi_pitch: 64, velocity_dyn: 0.9, channel: -1, tier_index: 0 },
            SidSequenceNote { start_sec: 0.0, gate_sec: 0.45, midi_pitch: 67, velocity_dyn: 0.9, channel: -1, tier_index: 0 },
        ];
        let mut g_tri = g_solo;
        g_tri.sr = 0xF5;
        g_tri.wt_wave[0] = 0x11; // pure Triangle for razor-sharp fundamental peaks
        let layers_tri = [SequenceLayerSpec {
            genome: g_tri,
            filter: FilterSpec::default(),
            detune_cents: 0.0,
            vol: 15,
        }];
        let chord_wav = render_sidfont_sequence_stereo(&tier_1v, &layers_tri, &chord_notes, 0.50, false, 1, true, sr);
        let mono: Vec<f32> = chord_wav.chunks_exact(2).map(|lr| lr[0]).collect();
        let goertzel_mag = |freq_hz: f64| -> f32 {
            let s0 = (0.08 * sr as f64) as usize;
            let len = (0.30 * sr as f64) as usize;
            let w = 2.0 * std::f64::consts::PI * freq_hz / sr as f64;
            let (mut re, mut im) = (0.0f64, 0.0f64);
            for (k, &x) in mono[s0..s0 + len].iter().enumerate() {
                re += (x as f64) * (w * k as f64).cos();
                im -= (x as f64) * (w * k as f64).sin();
            }
            ((re * re + im * im).sqrt() / len as f64) as f32
        };
        let mag_c4 = goertzel_mag(261.6256);
        let mag_e4 = goertzel_mag(329.6276);
        let mag_g4 = goertzel_mag(391.9954);
        let min_triad = mag_c4.min(mag_e4).min(mag_g4);
        let max_triad = mag_c4.max(mag_e4).max(mag_g4);
        assert!(
            min_triad > 0.01 && min_triad > 0.30 * max_triad,
            "3-note LRU chord must sound all 3 voices simultaneously (C4={mag_c4:.4}, E4={mag_e4:.4}, G4={mag_g4:.4})"
        );

        // (c) 2-SID & 3-SID stateful stereo output is non-silent, finite, and wide
        for n_chips in [2usize, 3usize] {
            let tier_cs = [SidSequenceTier {
                layer_offset: 0,
                layer_count: n_chips as u32,
                voices_per_chip: 1,
                _pad: [0; 3],
            }];
            let mut lspecs = Vec::with_capacity(n_chips);
            for k in 0..n_chips {
                lspecs.push(SequenceLayerSpec {
                    genome: g_solo,
                    filter: f_lp,
                    detune_cents: (k as f32) * 7.0 - 4.0,
                    vol: 15,
                });
            }
            let seq_wav = render_sidfont_sequence_stereo(&tier_cs, &lspecs, &chord_notes[..2], 0.55, false, 1, true, sr);
            assert!(seq_wav.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
            let rms_l = (seq_wav.chunks_exact(2).map(|lr| lr[0] * lr[0]).sum::<f32>() / (seq_wav.len() / 2) as f32).sqrt();
            let diff_lr: f32 = seq_wav.chunks_exact(2).map(|lr| (lr[0] - lr[1]).abs()).sum();
            assert!(rms_l > 0.02, "{n_chips}-SID sequence must be non-silent (rms={rms_l:.4})");
            assert!(diff_lr > 1.0, "{n_chips}-SID sequence must have stereo spread (diff_lr={diff_lr:.3})");
        }
    }

    #[test]
    fn test_drum_chatter_and_sanitize_safety() {
        use crate::drums::{compute_drum_audio_features, sanitize_drum_genome};

        let mut g_cmd = SidGenome::default();
        g_cmd.wt_len = 5;
        g_cmd.wt_wave[0] = 0x81;
        g_cmd.wt_note[0] = 0xBC;
        g_cmd.wt_wave[1] = 0x15;
        g_cmd.wt_note[1] = 0x9E;
        g_cmd.wt_wave[2] = 0xF2;
        g_cmd.wt_note[2] = 0x54;
        g_cmd.wt_wave[3] = 0x04;
        g_cmd.wt_note[3] = 0x80;
        g_cmd.wt_wave[4] = 0xF6;
        g_cmd.wt_note[4] = 0x08;
        sanitize_drum_genome(&mut g_cmd, 36, 1);
        assert_eq!(g_cmd.wt_wave[1], 0x15, "RingMod bit must be preserved");
        assert_eq!(g_cmd.wt_wave[2], 0xF2, "0xF2 porta-down cmd must be preserved");
        assert_eq!(g_cmd.wt_note[2], 0x54, "0xF2 speed byte must not be clamped as note");
        assert_eq!(g_cmd.wt_wave[4], 0xF6, "0xF6 SETSR cmd must not be stripped by !0x04");
        assert_eq!(g_cmd.wt_note[4], 0x08, "0xF6 SR byte must be preserved");

        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_smooth = SidGenome::default();
        g_smooth.ad = 0x0A;
        g_smooth.sr = 0x4A;
        g_smooth.firstwave = 0x09;
        g_smooth.wt_len = 1;
        g_smooth.wt_wave[0] = 0x81;
        g_smooth.wt_note[0] = 0xDC;

        let mut g_chatter = g_smooth;
        g_chatter.wt_len = 2;
        g_chatter.wt_loop = 0;
        g_chatter.wt_wave[0] = 0x21;
        g_chatter.wt_note[0] = 0xDA;
        g_chatter.wt_wave[1] = 0x81;
        g_chatter.wt_note[1] = 0xDC;

        let (w_smooth, _) = renderer.synthesize_genome_with_len_ex(
            &g_smooth, 46, 0.50, 1.0, 1, None, true, true, Some(0.90),
        );
        let (w_chatter, _) = renderer.synthesize_genome_with_len_ex(
            &g_chatter, 46, 0.50, 1.0, 1, None, true, true, Some(0.90),
        );
        let f_smooth = compute_drum_audio_features(&w_smooth, sr);
        let f_chatter = compute_drum_audio_features(&w_chatter, sr);
        assert!(
            f_chatter.am_chatter > f_smooth.am_chatter + 0.08,
            "Saw<->Noise loop should have much higher am_chatter ({} vs {})",
            f_chatter.am_chatter,
            f_smooth.am_chatter
        );
        assert!(
            f_chatter.hf_band_chatter > f_smooth.hf_band_chatter + 0.15,
            "Saw<->Noise loop should have much higher hf_band_chatter ({} vs {})",
            f_chatter.hf_band_chatter,
            f_smooth.hf_band_chatter
        );
    }

    #[test]
    fn test_chipforge_optimize_drum_ex_hp_filter_and_tail() {
        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome::default();
        target_g.role_ch = 2;
        target_g.ad = 0x0A;
        target_g.sr = 0x5A;
        target_g.gatetimer = 0x02;
        target_g.firstwave = 0x09;
        target_g.wt_len = 1;
        target_g.wt_wave[0] = 0x81;
        target_g.wt_note[0] = 0xDF;

        let target_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x64,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let (ref_wav, _) = renderer.synthesize_genome_with_len_ex(
            &target_g,
            46,
            0.60,
            1.0,
            1,
            Some(&target_f),
            true,
            true,
            Some(1.20),
        );
        assert!(
            ref_wav.len() >= (1.18 * sr as f64) as usize,
            "min_total_sec should prevent truncation at gate + 0.45s"
        );

        let sample = NoteSample {
            midi_pitch: 46,
            gate_sec: 0.60,
            velocity_dyn: 1.0,
        };
        let mut bad_seed = SidGenome::default();
        bad_seed.ad = 0x02;
        bad_seed.sr = 0x02;
        bad_seed.wt_len = 1;
        bad_seed.wt_wave[0] = 0x11;
        bad_seed.wt_note[0] = 0x8C;

        let mut out_best = SidGenome::default();
        let mut out_filter = FilterSpec::default();
        let mut init_loss = 0.0f32;
        let mut best_loss = 0.0f32;
        let rc = unsafe {
            chipforge_optimize_drum_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &bad_seed,
                40,
                999,
                sr,
                0,
                1,
                1,
                &mut out_best,
                &mut out_filter,
                &mut init_loss,
                &mut best_loss,
            )
        };
        assert_eq!(rc, 0);
        assert!(
            best_loss < init_loss * 0.5,
            "drum_ex should strongly reduce loss (init={init_loss}, best={best_loss})"
        );
        assert_eq!(out_filter.filt_enabled, 1, "HP target should select an enabled filter");
    }

    #[test]
    fn test_chipforge_optimize_drum_2sid_and_rescue() {
        assert_eq!(std::mem::size_of::<Drum2SidResult>(), 168);

        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Two-layer percussion target: sustained/decaying low-mid body + highpass crisp noise sizzle
        let mut g_body = SidGenome::default();
        g_body.role_ch = 2;
        g_body.ad = 0x09;
        g_body.sr = 0x58;
        g_body.firstwave = 0x09;
        g_body.wt_len = 1;
        g_body.wt_wave[0] = 0x11;
        g_body.wt_note[0] = 0xAA;

        let mut g_noise = SidGenome::default();
        g_noise.role_ch = 2;
        g_noise.ad = 0x06;
        g_noise.sr = 0x05;
        g_noise.firstwave = 0x09;
        g_noise.wt_len = 1;
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xDF;
        let f_noise = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x70,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let (y1, _) = renderer.synthesize_genome_with_len_ex(
            &g_body, 38, 0.25, 1.0, 1, None, true, true, Some(0.50),
        );
        let (y2, _) = renderer.synthesize_genome_with_len_ex(
            &g_noise, 38, 0.25, 1.0, 1, Some(&f_noise), true, true, Some(0.50),
        );
        let n = y1.len().min(y2.len());
        let ref_wav: Vec<f32> = (0..n).map(|i| (15.0 * y1[i] + 10.0 * y2[i]) / 25.0).collect();

        let sample = NoteSample {
            midi_pitch: 38,
            gate_sec: 0.25,
            velocity_dyn: 1.0,
        };
        let seed = SidGenome::default();
        let mut res = Drum2SidResult::default();
        let rc = unsafe {
            chipforge_optimize_drum_2sid_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed,
                60,
                4242,
                sr,
                0,
                1,
                &mut res,
            )
        };
        assert_eq!(rc, 0);
        assert!(res.loss_1v.is_finite());
        assert!(res.loss_2sid.is_finite());
        assert_eq!(res.has_2sid, 1, "2-layer body+HP-noise target should trigger has_2sid=1");
        assert!((1..=15).contains(&res.vol2));
        assert!(
            res.loss_2sid <= res.loss_1v - 0.12,
            "2-SID loss {} should beat 1v loss {} by >= 0.12",
            res.loss_2sid,
            res.loss_1v
        );
    }

    #[test]
    fn test_cross_3v_lowpass_noise_rumble_penalty() {
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Clean tonal mid/short piano-like reference (Saw + Triangle across C4..B4)
        let mut g_tonal = SidGenome::default();
        g_tonal.ad = 0x09;
        g_tonal.sr = 0x76;
        g_tonal.firstwave = 0x21;
        g_tonal.wt_len = 2;
        g_tonal.wt_wave = [0x21, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        let mut g_tri = SidGenome::default();
        g_tri.ad = 0x0A;
        g_tri.sr = 0x86;
        g_tri.firstwave = 0x11;
        g_tri.wt_len = 1;
        g_tri.wt_wave[0] = 0x11;

        // Layer 3: quiet continuous LP $10 white noise hiss/rumble (vol=4/15, sustain 86% = 0xD)
        let mut g_noise = SidGenome::default();
        g_noise.ad = 0x08;
        g_noise.sr = 0xD8;
        g_noise.firstwave = 0x81;
        g_noise.wt_len = 1;
        g_noise.wt_wave[0] = 0x81;
        let f_lp10 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x10,
            filt_res: 0,
            filt_voice_mask: 0x01,
            ..Default::default()
        };

        let samples = vec![
            NoteSample { midi_pitch: 60, gate_sec: 0.18, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 67, gate_sec: 0.18, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 71, gate_sec: 0.18, velocity_dyn: 0.85 },
        ];
        let mut ref_feats = Vec::new();
        let mut clean_feats = Vec::new();
        let mut dirty_feats = Vec::new();

        for s in &samples {
            let (w1, ep1) = renderer.synthesize_genome_ex(&g_tonal, s.midi_pitch, s.gate_sec as f64, 1.0, 1, None, false, true);
            let (w2, ep2) = renderer.synthesize_genome_ex(&g_tri, s.midi_pitch, s.gate_sec as f64, 1.0, 1, None, false, true);
            let (wn, _) = renderer.synthesize_genome_ex(&g_noise, s.midi_pitch, s.gate_sec as f64, 1.0, 1, Some(&f_lp10), false, true);
            let n = w1.len().min(w2.len()).min(wn.len());
            let mut w_clean = Vec::with_capacity(n);
            let mut w_dirty = Vec::with_capacity(n);
            for i in 0..n {
                let c = (15.0 * w1[i] + 10.0 * w2[i]) / 25.0;
                w_clean.push(c);
                w_dirty.push((15.0 * w1[i] + 10.0 * w2[i] + 4.0 * wn[i]) / 29.0);
            }
            let ep = ep1.max(ep2);
            let rf = compute_audio_features(&w_clean, sr, s.midi_pitch, Some(s.gate_sec as f64), ep);
            let cf = rf.clone();
            let df = compute_audio_features(&w_dirty, sr, s.midi_pitch, Some(s.gate_sec as f64), ep);
            assert!(
                df.sub_rumble > rf.sub_rumble + 0.004,
                "Expected LP $10 noise layer to raise sub_rumble (dirty={}, ref={})",
                df.sub_rumble, rf.sub_rumble
            );
            ref_feats.push(rf);
            clean_feats.push(cf);
            dirty_feats.push(df);
        }

        let loss_clean = compute_patch_loss(&ref_feats, &clean_feats, &g_tonal, &[1.0, 1.0, 1.0], 0.0);
        let loss_dirty = compute_patch_loss(&ref_feats, &dirty_feats, &g_tonal, &[1.0, 1.0, 1.0], 0.0);
        assert!(
            loss_dirty > loss_clean + 0.01,
            "Expected continuous LP $10 noise layer on mid/short tonal patch to be penalized cleanly (dirty={loss_dirty:.5} vs clean={loss_clean:.5})"
        );
    }

    #[test]
    fn test_50hz_arpeggio_rejected_on_steady_organ() {
        let sr = 48_000u32;
        let gate_sec = 0.90f64;
        let total_sec = 1.25f64;
        let n_samp = (total_sec * sr as f64).round() as usize;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // 50 Hz 2-tick fifth arpeggio: wt=[11:00, 11:07], loop=0
        let mut g_arp = SidGenome::default();
        g_arp.ad = 0x09;
        g_arp.sr = 0xE6;
        g_arp.firstwave = 0xFF;
        g_arp.wt_len = 2;
        g_arp.wt_loop = 0;
        g_arp.wt_wave[0] = 0x11;
        g_arp.wt_note[0] = 0x00;
        g_arp.wt_wave[1] = 0x11;
        g_arp.wt_note[1] = 0x07;

        // Steady non-arpeggiating Triangle Organ patch
        let mut g_steady = g_arp;
        g_steady.wt_len = 1;
        g_steady.wt_loop = -1;
        g_steady.wt_wave[1] = 0;
        g_steady.wt_note[1] = 0;

        let pitches = [36i32, 60, 72];
        let mut ref_feats = Vec::new();
        let mut steady_feats = Vec::new();
        let mut arp_feats = Vec::new();

        for &p in &pitches {
            // Steady organ reference with H1 + H3 harmonic partials
            let f0 = crate::sid_model::midi_pitch_to_hz(p);
            let mut w_ref = vec![0.0f32; n_samp];
            for (i, out) in w_ref.iter_mut().enumerate() {
                let t = i as f64 / sr as f64;
                let env = if t < 0.015 {
                    t / 0.015
                } else if t <= gate_sec {
                    1.0
                } else {
                    (1.0 - (t - gate_sec) / 0.20).max(0.0)
                };
                *out = (env * (0.75 * (2.0 * std::f64::consts::PI * f0 * t).sin()
                    + 0.45 * (2.0 * std::f64::consts::PI * 3.0 * f0 * t).sin())) as f32;
            }
            let rf = compute_audio_features(&w_ref, sr, p, Some(gate_sec), 1.0);
            let (ws, eps) = renderer.synthesize_genome_ex(&g_steady, p, gate_sec, 0.85, 1, None, true, true);
            let fs = compute_audio_features(&ws, sr, p, Some(gate_sec), eps);
            let (wa, epa) = renderer.synthesize_genome_ex(&g_arp, p, gate_sec, 0.85, 1, None, true, true);
            let fa = compute_audio_features(&wa, sr, p, Some(gate_sec), epa);
            assert!(
                fa.tick_spec_flux > rf.tick_spec_flux * 2.0 + 0.10,
                "50Hz arpeggio must dramatically raise tick_spec_flux at pitch {p} (arp={}, ref={})",
                fa.tick_spec_flux, rf.tick_spec_flux
            );
            assert!(
                fa.tick_spec_flux > fs.tick_spec_flux * 2.0 + 0.10,
                "50Hz arpeggio must exceed steady synth tick_spec_flux at pitch {p} (arp={}, steady={})",
                fa.tick_spec_flux, fs.tick_spec_flux
            );
            ref_feats.push(rf);
            steady_feats.push(fs);
            arp_feats.push(fa);
        }

        let loss_steady = compute_patch_loss(&ref_feats, &steady_feats, &g_steady, &[0.85, 0.85, 0.85], 0.0);
        let loss_arp = compute_patch_loss(&ref_feats, &arp_feats, &g_arp, &[0.85, 0.85, 0.85], 0.0);
        assert!(
            loss_arp > loss_steady + 1.0,
            "Steady patch ({loss_steady:.4}) must cleanly beat 50Hz fifth arpeggio ({loss_arp:.4}) purely via audio metrics"
        );

        // Also verify slower 10 Hz / 5-tick held fifth arpeggio: wt=[11:00, 02:80, 11:07, 01:80], loop=0
        let mut g_arp5 = g_steady;
        g_arp5.wt_len = 4;
        g_arp5.wt_loop = 0;
        g_arp5.wt_wave = [0x11, 0x02, 0x11, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        g_arp5.wt_note = [0x00, 0x80, 0x07, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        let mut arp5_feats = Vec::new();
        for (i, &p) in pitches.iter().enumerate() {
            let (wa5, epa5) = renderer.synthesize_genome_ex(&g_arp5, p, gate_sec, 0.85, 1, None, true, true);
            let fa5 = compute_audio_features(&wa5, sr, p, Some(gate_sec), epa5);
            assert!(
                fa5.tick_spec_flux > ref_feats[i].tick_spec_flux * 1.15 + 0.04
                    || fa5.spec_roughness > ref_feats[i].spec_roughness * 2.0 + 0.04,
                "5-tick held fifth arpeggio must trigger tick_spec_flux or spec_roughness at pitch {p} (arp5 tflux={}, rough={} vs ref {}, {})",
                fa5.tick_spec_flux, fa5.spec_roughness, ref_feats[i].tick_spec_flux, ref_feats[i].spec_roughness
            );
            arp5_feats.push(fa5);
        }
        let loss_arp5 = compute_patch_loss(&ref_feats, &arp5_feats, &g_arp5, &[0.85, 0.85, 0.85], 0.0);
        assert!(
            loss_arp5 > loss_steady + 1.0,
            "Steady patch ({loss_steady:.4}) must cleanly beat 5-tick held fifth arpeggio ({loss_arp5:.4})"
        );
    }

    #[test]
    fn test_ffi_eval_cross_sid_loss_ex_parity() {
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g1 = SidGenome::default();
        g1.ad = 0x09;
        g1.sr = 0xA6;
        g1.wt_len = 1;
        g1.wt_wave[0] = 0x21;
        let f1 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x58,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let mut g2 = g1;
        g2.wt_wave[0] = 0x41;
        g2.pt_init = 0x0580;
        let f2 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x42,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let mut g3 = g1;
        g3.wt_wave[0] = 0x11;
        g3.wt_note[0] = 0x0C;
        let f3 = FilterSpec::default();

        let samples = vec![
            NoteSample { midi_pitch: 55, gate_sec: 0.25, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 64, gate_sec: 0.25, velocity_dyn: 0.85 },
        ];
        let mut ref_wavs: Vec<Vec<f32>> = Vec::new();
        let mut ref_feats: Vec<AudioFeatures> = Vec::new();
        for s in &samples {
            let wav = render_fallback_probe(&[0], s.midi_pitch, s.gate_sec, s.gate_sec + 0.30, sr, false);
            ref_feats.push(compute_audio_features(&wav, sr, s.midi_pitch, Some(s.gate_sec as f64), 1.0));
            ref_wavs.push(wav);
        }
        let wav_ptrs: Vec<*const f32> = ref_wavs.iter().map(|w| w.as_ptr()).collect();
        let wav_lens: Vec<usize> = ref_wavs.iter().map(|w| w.len()).collect();

        // 1. 1-layer parity with chipforge_eval_loss_ex (1V filtered + Same-Chip 2V)
        for vmode in [1i32, 2] {
            let l_single = unsafe {
                chipforge_eval_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &g1,
                    &f1,
                    sr,
                    0,
                    1,
                    vmode,
                    0.0,
                    1,
                    0,
                )
            };
            let det = [0.0f32];
            let vol = [15u8];
            let l_cross1 = unsafe {
                chipforge_eval_cross_sid_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &g1,
                    &f1,
                    det.as_ptr(),
                    vol.as_ptr(),
                    1,
                    sr,
                    0,
                    1,
                    vmode,
                    0.0,
                    1,
                    0,
                )
            };
            assert_eq!(l_single.to_bits(), l_cross1.to_bits(), "1-layer FFI mismatch for voices_mode={vmode}");
        }

        // 2. 2-layer and 3-layer parity against autotune::render_cross_sid_mix + compute_patch_loss
        let genomes = [g1, g2, g3];
        let filters = [f1, f2, f3];
        let detunes = [0.0f32, 7.5, -5.0];
        let vols = [15u8, 10, 6];
        for n_layers in [2usize, 3] {
            let mut layer_refs = Vec::with_capacity(n_layers);
            for k in 0..n_layers {
                let fo = (filters[k].filt_enabled != 0).then_some(&filters[k]);
                layer_refs.push((&genomes[k], fo, detunes[k], vols[k]));
            }
            let mut cand_feats = Vec::with_capacity(samples.len());
            let mut dyns = Vec::with_capacity(samples.len());
            for s in &samples {
                let (mix, ep) = render_cross_sid_mix(&layer_refs, s, &renderer, true);
                cand_feats.push(compute_audio_features(&mix, sr, s.midi_pitch, Some(s.gate_sec as f64), ep));
                dyns.push(s.velocity_dyn);
            }
            let expected = compute_patch_loss(&ref_feats, &cand_feats, &g1, &dyns, 0.0);
            let got = unsafe {
                chipforge_eval_cross_sid_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    detunes.as_ptr(),
                    vols.as_ptr(),
                    n_layers,
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    0,
                )
            };
            assert!(got.is_finite() && got >= 0.0);
            assert_eq!(got.to_bits(), expected.to_bits(), "{n_layers}-layer Cross-SID loss parity mismatch");
        }
    }

    #[test]
    fn test_ffi_eval_drum_loss_ex_parity() {
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_body = SidGenome::default();
        g_body.role_ch = 2;
        g_body.ad = 0x09;
        g_body.sr = 0x08;
        g_body.firstwave = 0x09;
        g_body.wt_len = 2;
        g_body.wt_wave = [0x11, 0xF2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        g_body.wt_note = [0xA8, 0x20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

        let mut g_noise = SidGenome::default();
        g_noise.role_ch = 2;
        g_noise.ad = 0x07;
        g_noise.sr = 0x06;
        g_noise.firstwave = 0x09;
        g_noise.wt_len = 1;
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xD6;
        let f_noise = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x68,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let (y1, _) = renderer.synthesize_genome_with_len_ex(
            &g_body, 38, 0.20, 1.0, 1, None, true, true, Some(0.45),
        );
        let (y2, _) = renderer.synthesize_genome_with_len_ex(
            &g_noise, 38, 0.20, 1.0, 1, Some(&f_noise), true, true, Some(0.45),
        );
        let n = y1.len().min(y2.len());
        let ref_wav: Vec<f32> = (0..n).map(|i| (15.0 * y1[i] + 9.0 * y2[i]) / 24.0).collect();

        let sample = NoteSample { midi_pitch: 38, gate_sec: 0.20, velocity_dyn: 1.0 };
        let seed = SidGenome::default();

        // 1-layer optimize + FFI re-eval parity
        let mut out_1g = SidGenome::default();
        let mut out_1f = FilterSpec::default();
        let mut init_l = 0.0f32;
        let mut best_l = 0.0f32;
        let rc1 = unsafe {
            chipforge_optimize_drum_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed,
                40,
                1364,
                sr,
                0,
                1,
                1,
                &mut out_1g,
                &mut out_1f,
                &mut init_l,
                &mut best_l,
            )
        };
        assert_eq!(rc1, 0);
        let det1 = [0.0f32];
        let vol1 = [15u8];
        let eval_1 = unsafe {
            chipforge_eval_drum_loss_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &out_1g,
                &out_1f,
                det1.as_ptr(),
                vol1.as_ptr(),
                1,
                sr,
                0,
                1,
                1,
            )
        };
        assert!((eval_1 - best_l).abs() <= 1e-6, "1-layer drum eval mismatch: {eval_1} vs {best_l}");

        // 2-layer optimize + FFI re-eval parity
        let mut res2 = Drum2SidResult::default();
        let rc2 = unsafe {
            chipforge_optimize_drum_2sid_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed,
                40,
                2026,
                sr,
                0,
                1,
                &mut res2,
            )
        };
        assert_eq!(rc2, 0);
        assert_eq!(res2.has_2sid, 1);
        let g2_arr = [res2.g1, res2.g2];
        let f2_arr = [res2.f1, res2.f2];
        let d2_arr = [0.0f32, res2.detune2_cents];
        let v2_arr = [15u8, res2.vol2];
        let eval_2 = unsafe {
            chipforge_eval_drum_loss_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                g2_arr.as_ptr(),
                f2_arr.as_ptr(),
                d2_arr.as_ptr(),
                v2_arr.as_ptr(),
                2,
                sr,
                0,
                1,
                1,
            )
        };
        assert!((eval_2 - res2.loss_2sid).abs() <= 1e-6, "2-layer drum eval mismatch: {eval_2} vs {}", res2.loss_2sid);
    }

    #[test]
    fn test_q1_early_pitch_jump_and_held_wt_note_penalized() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_ref = SidGenome::default();
        g_ref.ad = 0x09;
        g_ref.sr = 0xF8;
        g_ref.wt_len = 1;
        g_ref.wt_wave[0] = 0x41;
        g_ref.wt_note[0] = 0x00;

        let mut g_jump = g_ref;
        g_jump.wt_len = 3;
        g_jump.wt_wave[..3].copy_from_slice(&[0x41, 0x0B, 0x41]);
        g_jump.wt_note[..3].copy_from_slice(&[0x03, 0x80, 0x00]);

        let (w_ref, p_ref) = renderer.synthesize_genome(&g_ref, 60, 0.70, 1.0, 1, None, true);
        let (w_jump, p_jump) = renderer.synthesize_genome(&g_jump, 60, 0.70, 1.0, 1, None, true);
        let f_ref = compute_audio_features(&w_ref, sr, 60, Some(0.70), p_ref);
        let f_jump = compute_audio_features(&w_jump, sr, 60, Some(0.70), p_jump);

        assert!(
            f_ref.early_pitch_dev_st < 0.6,
            "steady reference should have ~0 early_pitch_dev_st, got {}",
            f_ref.early_pitch_dev_st
        );
        assert!(
            f_jump.early_pitch_dev_st >= 2.5,
            "+3 HT jump should be detected in early_pitch_dev_st, got {}",
            f_jump.early_pitch_dev_st
        );

        let loss_ref = compute_patch_loss(&[f_ref.clone()], &[f_ref.clone()], &g_ref, &[1.0], 0.0);
        let loss_jump = compute_patch_loss(&[f_ref], &[f_jump], &g_jump, &[1.0], 0.0);
        assert!(
            loss_jump > loss_ref + 5.0,
            "+3 HT early jump must be strongly penalized: loss_jump={loss_jump} vs loss_ref={loss_ref}"
        );
    }

    #[test]
    fn test_q2_seashore_release_slope_penalizes_abrupt_drop() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_slow = SidGenome::default();
        g_slow.ad = 0x49;
        g_slow.sr = 0xFA; // R = 10 slow release tail
        g_slow.wt_len = 1;
        g_slow.wt_wave[0] = 0x81;

        let mut g_abrupt = g_slow;
        g_abrupt.sr = 0xF4; // R = 4 (114 ms abrupt drop)

        let (w_ref, p_ref) = renderer.synthesize_genome(&g_slow, 60, 0.45, 1.0, 1, None, true);
        let (w_abrupt, p_abrupt) = renderer.synthesize_genome(&g_abrupt, 60, 0.45, 1.0, 1, None, true);
        let f_ref = compute_audio_features(&w_ref, sr, 60, Some(0.45), p_ref);
        let f_abrupt = compute_audio_features(&w_abrupt, sr, 60, Some(0.45), p_abrupt);

        let loss_self = compute_patch_loss(&[f_ref.clone()], &[f_ref.clone()], &g_slow, &[1.0], 0.0);
        let loss_abrupt = compute_patch_loss(&[f_ref], &[f_abrupt], &g_abrupt, &[1.0], 0.0);
        assert!(
            loss_abrupt > loss_self + 0.15,
            "abrupt R=4 release must be penalized against slow R=10 tail: loss_abrupt={loss_abrupt} vs loss_self={loss_self}"
        );
    }

    #[test]
    fn test_q3_silent_delay_encoding_and_voice_frames() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g = SidGenome::default();
        g.ad = 0x09;
        g.sr = 0xF8;
        g.wt_len = 1;
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0x00;

        for d in 1u8..=3u8 {
            let gd = crate::sid_model::with_silent_delay(&g, d);
            assert_eq!(gd.wt_wave[0], 0xE0, "leading silent step must be 0xE0");
            assert!(gd.wt_len <= 16);
            let vf = renderer.build_voice_frames(&gd, 60, 0.30, 1.0, 1, true, None, 0.0);
            for f in 0..(d as usize) {
                assert_eq!(
                    vf.frame_ctrl[f], 0x00,
                    "delay={d}: frame {f} must be silent (ctrl=0x00), got {:#04x}",
                    vf.frame_ctrl[f]
                );
            }
            assert_eq!(
                vf.frame_ctrl[d as usize], 0x41,
                "delay={d}: frame {d} must start active waveform 0x41"
            );
        }
    }
}
