use crate::live_synth::{LiveSidSynth, SidSynthPatch};
use crate::sf2_synth::load_soundfont_cached;
use crate::sid_model::{
    gt2_note_to_freq_word, FastGt2SidRenderer, FilterSpec, SidGenome, StatefulSidChip, PAL_FPS,
};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use once_cell::sync::Lazy;
use rayon::prelude::*;
use realfft::RealFftPlanner;
use rustysynth::{Synthesizer, SynthesizerSettings};
use std::f32::consts::TAU;
use std::fs::File;
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicI16, AtomicU16, AtomicU32, AtomicU64, AtomicU8, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

pub const NTSC_FPS: f64 = 1_022_727.0 / 17_095.0;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct MidiPreviewNote {
    pub start_sec: f32,
    pub dur_sec: f32,
    pub channel: i32,
    pub pitch: i32,
    pub vel: i32,
    pub prog: i32,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct SidPreviewNote {
    pub start_sec: f32,
    pub dur_sec: f32,
    pub pitch: i32,
    pub dyn_val: f32,
    pub genome: SidGenome,
    pub filter: FilterSpec,
    pub has_filter: u8,
}

/// Flat GT2 tracker cell (`4` bytes, align `1`).
/// Passed as a channel-major array of length `num_ch * total_rows` (`rows[ch * total_rows + row]`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeTrackerPreviewRow {
    pub note: u8,
    pub inst: u8,
    pub cmd: u8,
    pub data: u8,
}

/// Compact GT2 instrument definition for chip-stateful preview (`16` bytes, align `2`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeTrackerPreviewInst {
    pub ad: u8,
    pub sr: u8,
    pub gate_timer: u8,
    pub first_wave: u8,
    pub vib_delay: u8,
    pub is_per_note_filter: u8,
    pub _pad: u16,
    pub wt_ptr: u16,
    pub pt_ptr: u16,
    pub ft_ptr: u16,
    pub st_ptr: u16,
}

/// Chip-stateful GT2 tracker song descriptor (`160` bytes on 64-bit, align `8`).
#[repr(C)]
#[derive(Clone, Copy)]
pub struct NativeTrackerPreviewSong {
    pub num_sids: u32,
    pub multispeed: i32,
    pub sample_rate: u32,
    pub muted_voice_mask: u16,
    pub is_ntsc: u8,
    pub _pad0: u8,
    pub chip_is_6581: *const u8,
    pub total_rows: usize,
    pub row_times: *const f64,
    pub rows: *const NativeTrackerPreviewRow,
    pub insts: *const NativeTrackerPreviewInst,
    pub num_insts: usize,
    pub wt_l: *const u8,
    pub wt_r: *const u8,
    pub wt_len: usize,
    pub pt_l: *const u8,
    pub pt_r: *const u8,
    pub pt_len: usize,
    pub ft_l: *const u8,
    pub ft_r: *const u8,
    pub ft_len: usize,
    pub st_l: *const u8,
    pub st_r: *const u8,
    pub st_len: usize,
}

/// Channel controller / pitch-bend event for the SoundFont MIDI preview (time in seconds).
///
/// `kind == 0`: control change (`number` = controller 0..127, `value` = 0..127).
/// `kind == 1`: pitch bend (`value` = raw 14-bit 0..16383, `number` ignored).
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct MidiPreviewCtrl {
    pub time_sec: f32,
    pub channel: i32,
    pub kind: i32,
    pub number: i32,
    pub value: i32,
}

pub const MIDI_CTRL_KIND_CC: i32 = 0;
pub const MIDI_CTRL_KIND_PITCH_BEND: i32 = 1;

/// Variant order is the tie-break order at identical sample positions:
/// note-offs first, then channel state (controllers / bend), then note-ons.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum MidiEvKind {
    NoteOff = 0,
    Control = 1,
    PitchBend = 2,
    NoteOn = 3,
}

#[derive(Clone, Copy, Debug)]
pub(crate) struct ScheduledMidiEv {
    pub(crate) sample_idx: usize,
    pub(crate) kind: MidiEvKind,
    pub(crate) channel: i32,
    /// Pitch for notes, controller number for `Control`.
    pub(crate) pitch: i32,
    /// Velocity for notes, controller value (`Control`) or raw 14-bit bend (`PitchBend`).
    pub(crate) vel: i32,
    pub(crate) prog: i32,
}

const MAX_PREVIEW_SEC: f64 = 600.0;

#[inline]
fn sanitize_sec(val: f32, min_val: f64, max_val: f64) -> f64 {
    if val.is_finite() {
        (val as f64).clamp(min_val, max_val)
    } else {
        min_val
    }
}

/// SoundFont preview polyphony (rustysynth default is 64, which steals voices in dense MIDI passages).
pub(crate) const MIDI_PREVIEW_MAX_POLYPHONY: usize = 256;

/// Builds the time-ordered synth event list for the SoundFont preview.
pub(crate) fn schedule_midi_events(
    notes: &[MidiPreviewNote],
    ctrls: &[MidiPreviewCtrl],
    sr: u32,
    total_frames: usize,
) -> Vec<ScheduledMidiEv> {
    let mut events = Vec::with_capacity(notes.len() * 2 + ctrls.len());
    let max_end_sec = (total_frames as f64) / (sr as f64);
    for n in notes {
        let st = sanitize_sec(n.start_sec, 0.0, MAX_PREVIEW_SEC);
        let dur = sanitize_sec(n.dur_sec, 0.03, MAX_PREVIEW_SEC);
        let s_on = ((st * sr as f64).round() as usize).min(total_frames.saturating_sub(1));
        let s_off = (((st + dur).min(MAX_PREVIEW_SEC) * sr as f64).round() as usize).min(total_frames);
        let ch = n.channel.clamp(0, 15);
        let pitch = n.pitch.clamp(0, 127);
        let vel = n.vel.clamp(1, 127);
        let prog = n.prog.clamp(0, 127);
        events.push(ScheduledMidiEv {
            sample_idx: s_on,
            kind: MidiEvKind::NoteOn,
            channel: ch,
            pitch,
            vel,
            prog,
        });
        events.push(ScheduledMidiEv {
            sample_idx: s_off.max(s_on.saturating_add(1)),
            kind: MidiEvKind::NoteOff,
            channel: ch,
            pitch,
            vel: 0,
            prog,
        });
    }
    for c in ctrls {
        let at = sanitize_sec(c.time_sec, 0.0, MAX_PREVIEW_SEC);
        if at > max_end_sec {
            continue;
        }
        let sample_idx = ((at * sr as f64).round() as usize).min(total_frames.saturating_sub(1));
        let channel = c.channel.clamp(0, 15);
        match c.kind {
            MIDI_CTRL_KIND_CC => events.push(ScheduledMidiEv {
                sample_idx,
                kind: MidiEvKind::Control,
                channel,
                pitch: c.number.clamp(0, 127),
                vel: c.value.clamp(0, 127),
                prog: 0,
            }),
            MIDI_CTRL_KIND_PITCH_BEND => events.push(ScheduledMidiEv {
                sample_idx,
                kind: MidiEvKind::PitchBend,
                channel,
                pitch: 0,
                vel: c.value.clamp(0, 16383),
                prog: 0,
            }),
            _ => {}
        }
    }
    events.sort_by_key(|e| (e.sample_idx, e.kind as u8));
    events
}

/// Renders a list of `MidiPreviewNote` (plus channel controller / pitch-bend events) into interleaved stereo PCM (`f32`, 2 channels).
pub fn render_midi_preview_pcm(
    sf2_path: Option<&str>,
    notes: &[MidiPreviewNote],
    ctrls: &[MidiPreviewCtrl],
    sample_rate: u32,
) -> Vec<f32> {
    let sr = sample_rate.clamp(22050, 192_000);
    if notes.is_empty() {
        return Vec::new();
    }

    let max_end_sec = notes
        .iter()
        .map(|n| {
            let st = sanitize_sec(n.start_sec, 0.0, MAX_PREVIEW_SEC);
            let dur = sanitize_sec(n.dur_sec, 0.03, MAX_PREVIEW_SEC);
            (st + dur).min(MAX_PREVIEW_SEC)
        })
        .fold(0.0_f64, f64::max)
        + 0.4;
    let max_frames = (MAX_PREVIEW_SEC * sr as f64).ceil() as usize;
    let total_frames = ((max_end_sec * sr as f64).ceil() as usize).clamp(1, max_frames.max(1));
    let total_samples = match total_frames.checked_mul(2) {
        Some(n) => n,
        None => return Vec::new(),
    };

    if let Some(path) = sf2_path.filter(|s| !s.trim().is_empty()) {
        if let Ok(sf2) = load_soundfont_cached(path) {
            let mut settings = SynthesizerSettings::new(sr as i32);
            settings.enable_reverb_and_chorus = true;
            settings.maximum_polyphony = MIDI_PREVIEW_MAX_POLYPHONY;
            if let Ok(mut synth) = Synthesizer::new(&sf2, &settings) {
                let events = schedule_midi_events(notes, ctrls, sr, total_frames);

                let mut last_prog = [-1_i32; 16];
                let mut pcm = vec![0.0_f32; total_samples];
                let mut ev_idx = 0usize;
                let block_size = 512usize;
                let mut left = vec![0.0_f32; block_size];
                let mut right = vec![0.0_f32; block_size];

                let mut cur_frame = 0usize;
                while cur_frame < total_frames {
                    while ev_idx < events.len() && events[ev_idx].sample_idx <= cur_frame {
                        let ev = events[ev_idx];
                        match ev.kind {
                            MidiEvKind::NoteOn => {
                                if ev.channel != 9 && last_prog[ev.channel as usize] != ev.prog {
                                    synth.process_midi_message(ev.channel, 0xC0, ev.prog, 0);
                                    last_prog[ev.channel as usize] = ev.prog;
                                }
                                synth.note_on(ev.channel, ev.pitch, ev.vel);
                            }
                            MidiEvKind::NoteOff => {
                                synth.note_off(ev.channel, ev.pitch);
                            }
                            MidiEvKind::Control => {
                                // Bank Select (CC 0 / CC 32) invalidates cached program so the next NoteOn
                                // re-emits 0xC0 even when the program number is unchanged.
                                if ev.pitch == 0 || ev.pitch == 32 {
                                    last_prog[ev.channel as usize] = -1;
                                }
                                synth.process_midi_message(ev.channel, 0xB0, ev.pitch, ev.vel);
                            }
                            MidiEvKind::PitchBend => {
                                synth.process_midi_message(ev.channel, 0xE0, ev.vel & 0x7F, (ev.vel >> 7) & 0x7F);
                            }
                        }
                        ev_idx += 1;
                    }

                    let next_ev = if ev_idx < events.len() {
                        events[ev_idx].sample_idx
                    } else {
                        total_frames
                    };
                    let step = (next_ev - cur_frame).clamp(1, block_size);
                    synth.render(&mut left[..step], &mut right[..step]);
                    for i in 0..step {
                        let dst = (cur_frame + i) * 2;
                        pcm[dst] = left[i];
                        pcm[dst + 1] = right[i];
                    }
                    cur_frame += step;
                }
                // Clip guard only: the render keeps its absolute SoundFont level (no content-dependent
                // loudness change); it is attenuated solely when the mix would exceed full scale.
                normalize_stereo_peak(&mut pcm, 1.0);
                return pcm;
            }
        }
    }

    // Fallback polyphonic synth if no SoundFont is loaded
    let mut pcm = vec![0.0_f32; total_samples];
    for n in notes {
        let st = sanitize_sec(n.start_sec, 0.0, MAX_PREVIEW_SEC);
        let dur = sanitize_sec(n.dur_sec, 0.03, MAX_PREVIEW_SEC);
        let start = ((st * sr as f64).round() as usize).min(total_frames);
        let len = ((dur * sr as f64).round() as usize).min(total_frames);
        let end = start.saturating_add(len).min(total_frames);
        let freq = 440.0_f32 * 2.0_f32.powf((n.pitch.clamp(12, 115) as f32 - 69.0) / 12.0);
        let amp = (n.vel.clamp(1, 127) as f32 / 127.0) * 0.16;
        let is_perc = n.channel == 9;
        let attack = (0.01 * sr as f32).max(1.0);
        let release = (0.05 * sr as f32).max(1.0);
        let mut rng_state = (n.pitch as u32).wrapping_mul(1664525).wrapping_add(1013904223);

        for f in start..end {
            let local = (f - start) as f32;
            let rem = (end - f) as f32;
            let env = (local / attack).min(1.0) * (rem / release).min(1.0);
            let s = if is_perc {
                rng_state = rng_state.wrapping_mul(1664525).wrapping_add(1013904223);
                let noise = ((rng_state >> 16) as f32 / 32768.0) - 1.0;
                noise * (-local / (0.06 * sr as f32)).exp()
            } else {
                let phase = (local * freq / sr as f32).fract();
                let saw = 2.0 * phase - 1.0;
                let sine = (TAU * phase).sin();
                0.65 * sine + 0.35 * saw
            };
            let v = s * amp * env;
            pcm[f * 2] += v;
            pcm[f * 2 + 1] += v;
        }
    }
    normalize_stereo_peak(&mut pcm, 1.0);
    pcm
}

/// Renders a list of `SidPreviewNote` into interleaved stereo PCM (`f32`, 2 channels).
pub fn render_sid_preview_pcm(
    notes: &[SidPreviewNote],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> Vec<f32> {
    let sr = sample_rate.max(22050);
    if notes.is_empty() {
        return Vec::new();
    }

    let rendered: Vec<(usize, Vec<f32>)> = notes
        .par_iter()
        .map(|n| {
            let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
            let f_opt = if n.has_filter != 0 {
                Some(&n.filter)
            } else {
                None
            };
            let (wav, _) = renderer.synthesize_genome(
                &n.genome,
                n.pitch,
                n.dur_sec.max(0.02) as f64,
                n.dyn_val.clamp(0.05, 1.0) as f64,
                1,
                f_opt,
                false,
            );
            let start_frame = ((n.start_sec.max(0.0) as f64) * sr as f64).round() as usize;
            (start_frame, wav)
        })
        .collect();

    let total_frames = rendered
        .iter()
        .map(|(st, w)| st + w.len())
        .max()
        .unwrap_or(1)
        .max(1);
    let mut pcm = vec![0.0_f32; total_frames * 2];
    for (start, wav) in rendered {
        for (i, &s) in wav.iter().enumerate() {
            let idx = (start + i) * 2;
            if idx + 1 < pcm.len() {
                pcm[idx] += s * 0.45;
                pcm[idx + 1] += s * 0.45;
            }
        }
    }
    normalize_stereo_peak(&mut pcm, 0.90);
    pcm
}

pub const MAX_SCOPE_VOICES: usize = 9;

/// 0 = Mono, 1 = VICE Hardware Stereo (100/0, 0/100, 100/100), 2 = Headphone Crossfeed (85/25, 25/85, 80/80).
static VICE_STEREO_MODE: std::sync::atomic::AtomicU8 = std::sync::atomic::AtomicU8::new(0);

pub fn set_vice_stereo_mode(mode: u8) {
    VICE_STEREO_MODE.store(mode, Ordering::SeqCst);
}

/// Safe 1-SID linear chip gain targeting <= -0.5 dBTP with zero clipping even on resonant 3-voice chords.
pub(crate) const BASE_1SID_SAFE_SCALE: f32 = 0.21;

/// Maximum summed stereo bus gain (L or R) across `n_sids` chips for the given `stereo_mode`.
#[inline]
pub(crate) fn max_bus_gain(n_sids: usize, stereo_mode: u8) -> f32 {
    let chips = n_sids.max(1);
    let (mut sum_l, mut sum_r) = (0.0_f32, 0.0_f32);
    for c in 0..chips {
        let (gl, gr) = vice_chip_gains(c * 3, stereo_mode);
        sum_l += gl;
        sum_r += gr;
    }
    sum_l.max(sum_r).max(1e-3)
}

/// Static, pumping-free per-chip scale giving identical peak headroom across 1/2/3-SID and stereo modes.
#[inline]
pub(crate) fn compute_chip_scale(n_sids: usize, stereo_mode: u8) -> f32 {
    BASE_1SID_SAFE_SCALE / max_bus_gain(n_sids, stereo_mode)
}

#[inline]
pub(crate) fn vice_chip_gains(voice_idx: usize, stereo_mode: u8) -> (f32, f32) {
    match stereo_mode {
        1 => match voice_idx / 3 {
            0 => (1.0, 0.0), // SID 1 ($D400): 100% Left, 0% Right (VICE c64sound.c)
            1 => (0.0, 1.0), // SID 2 ($D420): 0% Left, 100% Right (VICE c64sound.c)
            _ => (1.0, 1.0), // SID 3 ($D440): 100% Left, 100% Right (VICE c64sound.c)
        },
        2 => match voice_idx / 3 {
            0 => (0.85, 0.25), // SID 1: Headphone Left with gentle crossfeed
            1 => (0.25, 0.85), // SID 2: Headphone Right with gentle crossfeed
            _ => (0.80, 0.80), // SID 3: Headphone Center
        },
        _ => (1.0, 1.0),
    }
}

/// Renders a list of `SidPreviewNote` into interleaved stereo PCM plus per-voice `i16` mono tracks
/// (only allocated for voices that actually contain notes) for real hardware-faithful oscilloscopes.
pub fn render_sid_preview_pcm_with_voices(
    notes: &[SidPreviewNote],
    voice_indices: &[u8],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> (Vec<f32>, Vec<Vec<i16>>) {
    let sr = sample_rate.max(22050);
    if notes.is_empty() {
        return (Vec::new(), Vec::new());
    }

    let rendered: Vec<(usize, usize, Vec<f32>)> = notes
        .par_iter()
        .enumerate()
        .map(|(idx, n)| {
            let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
            let f_opt = if n.has_filter != 0 {
                Some(&n.filter)
            } else {
                None
            };
            let (wav, _) = renderer.synthesize_genome(
                &n.genome,
                n.pitch,
                n.dur_sec.max(0.02) as f64,
                n.dyn_val.clamp(0.05, 1.0) as f64,
                1,
                f_opt,
                false,
            );
            let start_frame = ((n.start_sec.max(0.0) as f64) * sr as f64).round() as usize;
            let v_idx = voice_indices.get(idx).copied().unwrap_or(0) as usize;
            (v_idx, start_frame, wav)
        })
        .collect();

    let total_frames = rendered
        .iter()
        .map(|(_, st, w)| st + w.len())
        .max()
        .unwrap_or(1)
        .max(1);

    let mut used_voices = [false; MAX_SCOPE_VOICES];
    for &(v_idx, _, _) in &rendered {
        if v_idx < MAX_SCOPE_VOICES {
            used_voices[v_idx] = true;
        }
    }

    let mut pcm = vec![0.0_f32; total_frames * 2];
    let mut voice_f32: Vec<Vec<f32>> = (0..MAX_SCOPE_VOICES)
        .map(|v| {
            if used_voices[v] {
                vec![0.0_f32; total_frames]
            } else {
                Vec::new()
            }
        })
        .collect();

    let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);
    for (v_idx, start, wav) in rendered {
        let has_v = v_idx < MAX_SCOPE_VOICES && !voice_f32[v_idx].is_empty();
        let (gl, gr) = vice_chip_gains(v_idx, stereo_mode);
        for (i, &s) in wav.iter().enumerate() {
            let f = start + i;
            let idx = f * 2;
            if idx + 1 < pcm.len() {
                let scaled = s * 0.45;
                pcm[idx] += scaled * gl;
                pcm[idx + 1] += scaled * gr;
                if has_v && f < voice_f32[v_idx].len() {
                    voice_f32[v_idx][f] += s;
                }
            }
        }
    }

    normalize_stereo_peak(&mut pcm, 0.90);

    // DC-block and normalize each active voice buffer into compact i16 for real-time oscilloscope display.
    let r_dc = 0.9985_f32;
    let voice_i16: Vec<Vec<i16>> = voice_f32
        .into_iter()
        .map(|mut buf| {
            if buf.is_empty() {
                return Vec::new();
            }
            let mut x1 = 0.0_f32;
            let mut y1 = 0.0_f32;
            let mut peak = 0.0_f32;
            for s in buf.iter_mut() {
                let x = *s;
                let y = x - x1 + r_dc * y1;
                x1 = x;
                y1 = y;
                *s = y;
                let a = y.abs();
                if a > peak {
                    peak = a;
                }
            }
            let gain = if peak > 1.0 { 1.0 / peak } else { 1.0 };
            buf.into_iter()
                .map(|s| ((s * gain).clamp(-1.0, 1.0) * 32767.0).round() as i16)
                .collect()
        })
        .collect();

    (pcm, voice_i16)
}

fn normalize_stereo_peak(pcm: &mut [f32], target_peak: f32) {
    let peak = pcm.iter().map(|v| v.abs()).fold(0.0_f32, f32::max);
    if peak > target_peak && peak > 1e-6 {
        let gain = target_peak / peak;
        for v in pcm.iter_mut() {
            *v *= gain;
        }
    }
}

const CTRL_STRIDE: usize = 128;
const MAX_SID_CHIPS: usize = MAX_SCOPE_VOICES / 3;

struct ProgressiveAudioBuffer {
    samples: Vec<AtomicU32>,
    voice_mono: Vec<Vec<AtomicI16>>,
    voice_mix_mono: Vec<Vec<AtomicI16>>,
    voice_ctrl: Vec<Vec<AtomicU8>>,
    chip_regs: Vec<Vec<[AtomicU8; 25]>>,
    buffered_frames: AtomicUsize,
    render_done: AtomicBool,
    total_frames: usize,
    sample_rate: u32,
}

#[derive(Clone)]
enum AudioData {
    Static {
        samples: Arc<Vec<f32>>,
        voice_mono: Arc<Vec<Vec<i16>>>,
        total_frames: usize,
        sample_rate: u32,
    },
    Progressive(Arc<ProgressiveAudioBuffer>),
}

impl AudioData {
    fn empty() -> Self {
        Self::Static {
            samples: Arc::new(Vec::new()),
            voice_mono: Arc::new(Vec::new()),
            total_frames: 0,
            sample_rate: 44100,
        }
    }

    #[inline]
    fn total_frames(&self) -> usize {
        match self {
            Self::Static { total_frames, .. } => *total_frames,
            Self::Progressive(p) => p.total_frames,
        }
    }

    #[inline]
    fn sample_rate(&self) -> u32 {
        match self {
            Self::Static { sample_rate, .. } => *sample_rate,
            Self::Progressive(p) => p.sample_rate,
        }
    }

    #[inline]
    fn buffered_frames(&self) -> usize {
        match self {
            Self::Static { total_frames, .. } => *total_frames,
            Self::Progressive(p) => p.buffered_frames.load(Ordering::Acquire).min(p.total_frames),
        }
    }

    #[inline]
    fn is_render_done(&self) -> bool {
        match self {
            Self::Static { .. } => true,
            Self::Progressive(p) => p.render_done.load(Ordering::Acquire),
        }
    }

    #[inline]
    fn is_empty(&self) -> bool {
        match self {
            Self::Static { samples, .. } => samples.is_empty(),
            Self::Progressive(p) => p.samples.is_empty(),
        }
    }

    #[inline]
    fn sample_lr(&self, frame_idx: usize) -> (f32, f32) {
        let idx = frame_idx * 2;
        match self {
            Self::Static { samples, .. } => {
                let l = samples.get(idx).copied().unwrap_or(0.0);
                let r = samples.get(idx + 1).copied().unwrap_or(l);
                (l, r)
            }
            Self::Progressive(p) => {
                let l = p
                    .samples
                    .get(idx)
                    .map(|a| f32::from_bits(a.load(Ordering::Relaxed)))
                    .unwrap_or(0.0);
                let r = p
                    .samples
                    .get(idx + 1)
                    .map(|a| f32::from_bits(a.load(Ordering::Relaxed)))
                    .unwrap_or(l);
                (l, r)
            }
        }
    }

    #[inline]
    fn sample_lr_with_mute(&self, frame_idx: usize, mute_mask: u16, stereo_mode: u8) -> (f32, f32) {
        if mute_mask == 0 {
            return self.sample_lr(frame_idx);
        }
        const INV_I16: f32 = 1.0 / 32767.0;
        match self {
            Self::Progressive(p) => {
                let max_v = p.voice_mix_mono.len().min(MAX_SCOPE_VOICES);
                let mut yl = 0.0_f32;
                let mut yr = 0.0_f32;
                let mut has_any = false;
                for v in 0..max_v {
                    if (mute_mask & (1 << v)) == 0 && !p.voice_mix_mono[v].is_empty() {
                        let s = p.voice_mix_mono[v]
                            .get(frame_idx)
                            .map(|a| a.load(Ordering::Relaxed))
                            .unwrap_or(0) as f32
                            * INV_I16;
                        let (gl, gr) = vice_chip_gains((v / 3) * 3, stereo_mode);
                        yl += s * gl;
                        yr += s * gr;
                        has_any = true;
                    }
                }
                if !has_any {
                    return (0.0, 0.0);
                }
                (soft_limit_sample(yl), soft_limit_sample(yr))
            }
            Self::Static { voice_mono, .. } => {
                let max_v = voice_mono.len().min(MAX_SCOPE_VOICES);
                let active_voices = (0..max_v)
                    .rfind(|&v| !voice_mono[v].is_empty())
                    .map_or(0, |last| last + 1);
                if active_voices == 0 {
                    return (0.0, 0.0);
                }
                let n_sids = (active_voices.clamp(1, MAX_SCOPE_VOICES) + 2) / 3;
                let chip_scale = compute_chip_scale(n_sids, stereo_mode);
                let mut yl = 0.0_f32;
                let mut yr = 0.0_f32;
                for v in 0..active_voices {
                    if (mute_mask & (1 << v)) == 0 && !voice_mono[v].is_empty() {
                        let s = voice_mono[v].get(frame_idx).copied().unwrap_or(0) as f32
                            * INV_I16
                            * chip_scale;
                        let (gl, gr) = vice_chip_gains((v / 3) * 3, stereo_mode);
                        yl += s * gl;
                        yr += s * gr;
                    }
                }
                (soft_limit_sample(yl), soft_limit_sample(yr))
            }
        }
    }

    #[inline]
    fn voice_count(&self) -> usize {
        match self {
            Self::Static { voice_mono, .. } => voice_mono.len(),
            Self::Progressive(p) => p.voice_mono.len(),
        }
    }

    #[inline]
    fn voice_is_empty(&self, voice_idx: usize) -> bool {
        match self {
            Self::Static { voice_mono, .. } => {
                voice_mono.get(voice_idx).is_none_or(|v| v.is_empty())
            }
            Self::Progressive(p) => p
                .voice_mono
                .get(voice_idx)
                .is_none_or(|v| v.is_empty()),
        }
    }

    #[inline]
    fn voice_len(&self, voice_idx: usize, avail_frames: usize) -> usize {
        match self {
            Self::Static { voice_mono, .. } => voice_mono
                .get(voice_idx)
                .map_or(0, |v| v.len().min(avail_frames)),
            Self::Progressive(p) => p
                .voice_mono
                .get(voice_idx)
                .map_or(0, |v| v.len().min(avail_frames)),
        }
    }

    #[inline]
    fn voice_sample_f32(&self, voice_idx: usize, frame_idx: usize) -> f32 {
        const INV_I16: f32 = 1.0 / 32767.0;
        let q = match self {
            Self::Static { voice_mono, .. } => voice_mono
                .get(voice_idx)
                .and_then(|v| v.get(frame_idx))
                .copied()
                .unwrap_or(0),
            Self::Progressive(p) => p
                .voice_mono
                .get(voice_idx)
                .and_then(|v| v.get(frame_idx))
                .map(|a| a.load(Ordering::Relaxed))
                .unwrap_or(0),
        };
        q as f32 * INV_I16
    }

    #[cfg(test)]
    #[inline]
    fn voice_mix_sample_f32(&self, voice_idx: usize, frame_idx: usize) -> f32 {
        const INV_I16: f32 = 1.0 / 32767.0;
        match self {
            Self::Progressive(p) => p
                .voice_mix_mono
                .get(voice_idx)
                .and_then(|v| v.get(frame_idx))
                .map(|a| a.load(Ordering::Relaxed) as f32 * INV_I16)
                .unwrap_or(0.0),
            Self::Static { .. } => self.voice_sample_f32(voice_idx, frame_idx),
        }
    }

    #[inline]
    fn voice_sample_i16(&self, voice_idx: usize, frame_idx: usize) -> i16 {
        match self {
            Self::Static { voice_mono, .. } => voice_mono
                .get(voice_idx)
                .and_then(|v| v.get(frame_idx))
                .copied()
                .unwrap_or(0),
            Self::Progressive(p) => p
                .voice_mono
                .get(voice_idx)
                .and_then(|v| v.get(frame_idx))
                .map(|a| a.load(Ordering::Relaxed))
                .unwrap_or(0),
        }
    }
}

struct RenderJob {
    cancel: Arc<AtomicBool>,
    handle: Option<std::thread::JoinHandle<()>>,
}

struct SharedAudioBuffer {
    data: AudioData,
}

struct PlayerControl {
    buffer: Mutex<SharedAudioBuffer>,
    render_job: Mutex<Option<RenderJob>>,
    load_epoch: AtomicU64,
    frame_pos: AtomicUsize,
    loop_start: AtomicUsize,
    loop_end: AtomicUsize,
    buffer_gen: AtomicU64,
    speed_pct: AtomicU32,
    live_voice_mute_mask: AtomicU16,
    is_playing: AtomicBool,
    stream_started: AtomicBool,
}

static PLAYER: Lazy<Arc<PlayerControl>> = Lazy::new(|| {
    Arc::new(PlayerControl {
        buffer: Mutex::new(SharedAudioBuffer {
            data: AudioData::empty(),
        }),
        render_job: Mutex::new(None),
        load_epoch: AtomicU64::new(0),
        frame_pos: AtomicUsize::new(0),
        loop_start: AtomicUsize::new(0),
        loop_end: AtomicUsize::new(0),
        buffer_gen: AtomicU64::new(0),
        speed_pct: AtomicU32::new(100),
        live_voice_mute_mask: AtomicU16::new(0),
        is_playing: AtomicBool::new(false),
        stream_started: AtomicBool::new(false),
    })
});

pub fn set_live_voice_mute_mask(mask: u16) {
    PLAYER.live_voice_mute_mask.store(mask, Ordering::Relaxed);
}

fn cancel_and_join_render_job() {
    if let Ok(mut guard) = PLAYER.render_job.lock() {
        if let Some(mut job) = guard.take() {
            job.cancel.store(true, Ordering::SeqCst);
            if let Some(handle) = job.handle.take() {
                let _ = handle.join();
            }
        }
    }
}

const LIVE_RING_LEN: usize = 2048;
const LIVE_CHUNK_FRAMES: usize = 2048;
const LIVE_CMD_CAP: usize = 256;

struct LiveRing {
    buf: [f32; LIVE_RING_LEN],
    write_pos: usize,
    sample_rate: u32,
    active: bool,
}

enum LiveSynthCmd {
    NoteOn {
        note: SidPreviewNote,
        inst_id: u16,
        velocity: f32,
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
    },
    NotesOn {
        notes: [SidPreviewNote; 6],
        inst_ids: [u16; 6],
        count: usize,
        key_pitch: i32,
        velocity: f32,
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
    },
    UpdateParams {
        inst_id: u16,
        patch: SidSynthPatch,
    },
    SetSpeedTable {
        st_l: Vec<u8>,
        st_r: Vec<u8>,
    },
    NoteOff {
        pitch: i32,
    },
    AllNotesOff,
}

fn apply_live_synth_cmd(live_synth: &mut LiveSidSynth, cmd: LiveSynthCmd) {
    match cmd {
        LiveSynthCmd::NoteOn {
            note,
            inst_id,
            velocity,
            is_6581,
            multispeed,
            auto_release_sec,
        } => {
            live_synth.note_on(&note, inst_id, velocity, is_6581, multispeed, auto_release_sec);
        }
        LiveSynthCmd::NotesOn {
            notes,
            inst_ids,
            count,
            key_pitch,
            velocity,
            is_6581,
            multispeed,
            auto_release_sec,
        } => {
            let n = count.min(notes.len());
            live_synth.notes_on(
                &notes[..n],
                &inst_ids[..n],
                key_pitch,
                velocity,
                is_6581,
                multispeed,
                auto_release_sec,
            );
        }
        LiveSynthCmd::UpdateParams { inst_id, patch } => {
            live_synth.update_params(inst_id, &patch);
        }
        LiveSynthCmd::SetSpeedTable { st_l, st_r } => {
            live_synth.set_speed_table(&st_l, &st_r);
        }
        LiveSynthCmd::NoteOff { pitch } => {
            live_synth.note_off(pitch);
        }
        LiveSynthCmd::AllNotesOff => {
            live_synth.all_notes_off();
        }
    }
}

static LIVE_CMD_CH: Lazy<(
    std::sync::mpsc::SyncSender<LiveSynthCmd>,
    Mutex<Option<std::sync::mpsc::Receiver<LiveSynthCmd>>>,
)> = Lazy::new(|| {
    let (tx, rx) = std::sync::mpsc::sync_channel(LIVE_CMD_CAP);
    (tx, Mutex::new(Some(rx)))
});

struct CmdRxHolder(Option<std::sync::mpsc::Receiver<LiveSynthCmd>>);

impl Drop for CmdRxHolder {
    fn drop(&mut self) {
        if let Some(rx) = self.0.take() {
            if let Ok(mut g) = LIVE_CMD_CH.1.lock() {
                *g = Some(rx);
            }
        }
    }
}

static LIVE_RING: Lazy<Mutex<LiveRing>> = Lazy::new(|| {
    Mutex::new(LiveRing {
        buf: [0.0; LIVE_RING_LEN],
        write_pos: 0,
        sample_rate: 44100,
        active: false,
    })
});

pub fn live_note_on(
    note: &SidPreviewNote,
    inst_id: u16,
    velocity: f32,
    is_6581: bool,
    multispeed: i32,
    auto_release_sec: f32,
) {
    ensure_audio_thread_started();
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NoteOn {
        note: *note,
        inst_id,
        velocity,
        is_6581,
        multispeed,
        auto_release_sec,
    });
}

pub fn live_notes_on(
    notes: &[SidPreviewNote],
    inst_ids: &[u16],
    key_pitch: i32,
    velocity: f32,
    is_6581: bool,
    multispeed: i32,
    auto_release_sec: f32,
) {
    if notes.is_empty() {
        return;
    }
    ensure_audio_thread_started();
    let count = notes.len().min(6);
    let mut buf = [notes[0]; 6];
    buf[..count].copy_from_slice(&notes[..count]);
    let mut id_buf = [0u16; 6];
    let id_count = count.min(inst_ids.len());
    id_buf[..id_count].copy_from_slice(&inst_ids[..id_count]);
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NotesOn {
        notes: buf,
        inst_ids: id_buf,
        count,
        key_pitch,
        velocity,
        is_6581,
        multispeed,
        auto_release_sec,
    });
}

pub fn live_update_params(inst_id: u16, patch: &SidSynthPatch) {
    ensure_audio_thread_started();
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::UpdateParams {
        inst_id,
        patch: *patch,
    });
}

pub fn live_set_speed_table(st_l: &[u8], st_r: &[u8]) {
    ensure_audio_thread_started();
    let len = st_l.len().min(st_r.len()).min(256);
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::SetSpeedTable {
        st_l: st_l[..len].to_vec(),
        st_r: st_r[..len].to_vec(),
    });
}

pub fn live_note_off(pitch: i32) {
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NoteOff { pitch });
}

pub fn live_all_notes_off() {
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::AllNotesOff);
}

struct SongCursorState {
    frac_cursor: f64,
    env_gain: f32,
    last_l: f32,
    last_r: f32,
    xfade_rem: usize,
    xfade_from_l: f32,
    xfade_from_r: f32,
}

impl SongCursorState {
    fn new() -> Self {
        Self {
            frac_cursor: 0.0,
            env_gain: 0.0,
            last_l: 0.0,
            last_r: 0.0,
            xfade_rem: 0,
            xfade_from_l: 0.0,
            xfade_from_r: 0.0,
        }
    }

    #[allow(clippy::too_many_arguments)]
    #[inline]
    fn step_frame(
        &mut self,
        data: &AudioData,
        total_frames: usize,
        avail_frames: usize,
        render_done: bool,
        has_loop: bool,
        l_start: usize,
        l_end: usize,
        step: f64,
        xfade_len: usize,
        ramp_up: f32,
        ramp_down: f32,
        mute_mask: u16,
        stereo_mode: u8,
    ) -> (f32, f32, bool) {
        let p0 = self.frac_cursor as usize;
        if has_loop && p0 >= l_end {
            if self.env_gain > 0.05 {
                self.xfade_rem = xfade_len;
                self.xfade_from_l = self.last_l;
                self.xfade_from_r = self.last_r;
            }
            self.frac_cursor = l_start as f64;
        }
        let idx0 = self.frac_cursor as usize;
        if idx0 < avail_frames {
            let idx1 = (idx0 + 1).min(avail_frames - 1);
            let t = (self.frac_cursor - idx0 as f64) as f32;
            let (l0, r0) = data.sample_lr_with_mute(idx0, mute_mask, stereo_mode);
            let (l1, r1) = data.sample_lr_with_mute(idx1, mute_mask, stereo_mode);
            let mut l = l0 + (l1 - l0) * t;
            let mut r = r0 + (r1 - r0) * t;
            if self.xfade_rem > 0 {
                let alpha = 1.0 - (self.xfade_rem as f32 / xfade_len as f32);
                l = self.xfade_from_l + (l - self.xfade_from_l) * alpha;
                r = self.xfade_from_r + (r - self.xfade_from_r) * alpha;
                self.xfade_rem -= 1;
            }
            self.env_gain = (self.env_gain + ramp_up).min(1.0);
            self.last_l = l;
            self.last_r = r;
            self.frac_cursor += step;
            (l * self.env_gain, r * self.env_gain, false)
        } else if !render_done && avail_frames < total_frames {
            // Buffering cleanly: wait at avail_frames with smooth silence until more chunks arrive.
            self.frac_cursor = avail_frames as f64;
            self.env_gain = (self.env_gain - ramp_down).max(0.0);
            if self.env_gain <= 1e-5 {
                self.last_l = 0.0;
                self.last_r = 0.0;
            }
            (self.last_l * self.env_gain, self.last_r * self.env_gain, false)
        } else {
            self.env_gain = (self.env_gain - ramp_down).max(0.0);
            let mut reached_end = false;
            if self.env_gain <= 1e-5 {
                self.last_l = 0.0;
                self.last_r = 0.0;
                reached_end = true;
            }
            (self.last_l * self.env_gain, self.last_r * self.env_gain, reached_end)
        }
    }
}

fn ensure_audio_thread_started() -> bool {
    if std::env::var_os("CHIPFORGE_HEADLESS_AUDIO").is_some_and(|v| v == "1") {
        return false;
    }
    if PLAYER.stream_started.swap(true, Ordering::SeqCst) {
        return true;
    }
    let ctrl = Arc::clone(&PLAYER);
    std::thread::spawn(move || {
        let host = cpal::default_host();
        let Some(device) = host.default_output_device() else {
            eprintln!("chipforge_dsp: no default audio output device found");
            ctrl.stream_started.store(false, Ordering::SeqCst);
            return;
        };
        let default_cfg = match device.default_output_config() {
            Ok(cfg) => cfg,
            Err(e) => {
                eprintln!("chipforge_dsp: failed to get default output config: {e}");
                ctrl.stream_started.store(false, Ordering::SeqCst);
                return;
            }
        };
        let config: cpal::StreamConfig = default_cfg.into();
        let device_sr = config.sample_rate.max(8000);
        let out_ch = (config.channels as usize).max(1);
        let err_fn = |err| {
            eprintln!("chipforge_dsp: audio stream error: {err}");
        };
        let ctrl_cb = Arc::clone(&ctrl);
        let (retire_tx, retire_rx) = std::sync::mpsc::sync_channel::<AudioData>(16);
        let cmd_rx = CmdRxHolder(LIVE_CMD_CH.1.lock().ok().and_then(|mut g| g.take()));
        let mut live_synth = LiveSidSynth::new();
        live_synth.set_sample_rate(device_sr);

        let mut cursor = SongCursorState::new();
        let mut last_seen_frame = usize::MAX;
        let mut last_seen_gen = u64::MAX;
        let xfade_len = ((0.012 * device_sr as f32).round() as usize).max(32);
        let ramp_up = 1.0_f32 / (0.003 * device_sr as f32).max(1.0);
        let ramp_down = 1.0_f32 / (0.018 * device_sr as f32).max(1.0);
        // Continuous output DC blocker (~10 Hz) eliminates any DC shift or click at the DAC
        let r_dc = 0.9985_f32;
        let mut dc_x1_l = 0.0_f32;
        let mut dc_y1_l = 0.0_f32;
        let mut dc_x1_r = 0.0_f32;
        let mut dc_y1_r = 0.0_f32;
        let mut local_live = [0.0_f32; LIVE_CHUNK_FRAMES];
        let mut cached_data = AudioData::empty();
        let mut cached_total_frames: usize = 0;
        let mut cached_buf_sr: u32 = 44100;

        let stream = match device.build_output_stream(
            config,
            move |data: &mut [f32], _: &cpal::OutputCallbackInfo| {
                // 1. Drain real-time synth commands without blocking or locking
                if let Some(rx) = cmd_rx.0.as_ref() {
                    live_synth.set_sample_rate(device_sr);
                    while let Ok(cmd) = rx.try_recv() {
                        apply_live_synth_cmd(&mut live_synth, cmd);
                    }
                }
                let live_active = live_synth.is_any_active();

                // 2. Refresh cached song buffer only when buffer_gen changed; retire old Arc off-thread
                let cur_gen = ctrl_cb.buffer_gen.load(Ordering::Acquire);
                if cur_gen != last_seen_gen {
                    if let Ok(g) = ctrl_cb.buffer.try_lock() {
                        let new_data = g.data.clone();
                        cached_total_frames = new_data.total_frames();
                        cached_buf_sr = new_data.sample_rate().max(8000);
                        let old_data = std::mem::replace(&mut cached_data, new_data);
                        let _ = retire_tx.try_send(old_data);
                        last_seen_gen = cur_gen;
                        let shared_pos = ctrl_cb.frame_pos.load(Ordering::Relaxed);
                        last_seen_frame = shared_pos;
                        cursor.frac_cursor = shared_pos as f64;
                        if cursor.env_gain > 0.05 {
                            cursor.xfade_rem = xfade_len;
                            cursor.xfade_from_l = cursor.last_l * cursor.env_gain;
                            cursor.xfade_from_r = cursor.last_r * cursor.env_gain;
                        } else {
                            cursor.xfade_rem = 0;
                        }
                        cursor.env_gain = 0.0;
                    }
                }

                // 3. Process output in bounded chunks (<= LIVE_CHUNK_FRAMES) so local_live never resizes
                let want_play = ctrl_cb.is_playing.load(Ordering::Relaxed);
                let has_song = want_play && cached_total_frames > 0 && !cached_data.is_empty();

                if has_song {
                    let total_frames = cached_total_frames;
                    let avail_frames = cached_data.buffered_frames().min(total_frames);
                    let render_done = cached_data.is_render_done();
                    let buf_sr = cached_buf_sr;
                    let shared_pos = ctrl_cb.frame_pos.load(Ordering::Relaxed);
                    if shared_pos != last_seen_frame {
                        if last_seen_frame != usize::MAX && cursor.env_gain > 0.05 {
                            cursor.xfade_rem = xfade_len;
                            cursor.xfade_from_l = cursor.last_l;
                            cursor.xfade_from_r = cursor.last_r;
                        }
                        cursor.frac_cursor = shared_pos as f64;
                    }

                    let l_start = ctrl_cb.loop_start.load(Ordering::Relaxed);
                    let l_end = ctrl_cb.loop_end.load(Ordering::Relaxed);
                    let has_loop = l_end > l_start && l_end <= total_frames;
                    let spd = ctrl_cb.speed_pct.load(Ordering::Relaxed).clamp(25, 200);
                    let step = (buf_sr as f64 / device_sr as f64) * (spd as f64 / 100.0);

                    for data_chunk in data.chunks_mut(LIVE_CHUNK_FRAMES * out_ch) {
                        let chunk_frames = data_chunk.len() / out_ch;
                        if live_active {
                            for s in &mut local_live[..chunk_frames] {
                                *s = live_synth.render_sample(device_sr);
                            }
                        } else {
                            local_live[..chunk_frames].fill(0.0);
                        }

                        if let Ok(mut ring) = LIVE_RING.try_lock() {
                            ring.sample_rate = device_sr;
                            ring.active = live_active;
                            if live_active {
                                for &s in &local_live[..chunk_frames] {
                                    let wp = ring.write_pos;
                                    ring.buf[wp] = s;
                                    ring.write_pos = (wp + 1) & (LIVE_RING_LEN - 1);
                                }
                            }
                        }

                        let mute_mask = ctrl_cb.live_voice_mute_mask.load(Ordering::Relaxed);
                        let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);
                        for (fi, frame) in data_chunk.chunks_exact_mut(out_ch).enumerate() {
                            let (song_l, song_r, reached_end) = cursor.step_frame(
                                &cached_data,
                                total_frames,
                                avail_frames,
                                render_done,
                                has_loop,
                                l_start,
                                l_end,
                                step,
                                xfade_len,
                                ramp_up,
                                ramp_down,
                                mute_mask,
                                stereo_mode,
                            );
                            if reached_end {
                                ctrl_cb.is_playing.store(false, Ordering::Relaxed);
                            }

                            let live = local_live[fi];
                            let xl = song_l + live;
                            let xr = song_r + live;
                            let yl = xl - dc_x1_l + r_dc * dc_y1_l;
                            dc_x1_l = xl;
                            dc_y1_l = yl;
                            let yr = xr - dc_x1_r + r_dc * dc_y1_r;
                            dc_x1_r = xr;
                            dc_y1_r = yr;

                            frame[0] = yl.clamp(-1.0, 1.0);
                            if out_ch > 1 {
                                frame[1] = yr.clamp(-1.0, 1.0);
                            }
                            for c in 2..out_ch {
                                frame[c] = 0.0;
                            }
                        }
                    }
                    let next_pos = (cursor.frac_cursor as usize).min(avail_frames);
                    last_seen_frame = next_pos;
                    ctrl_cb.frame_pos.store(next_pos, Ordering::Relaxed);
                } else {
                    // Never clear is_playing if a brand-new buffer hasn't been picked up yet!
                    if want_play && cur_gen == last_seen_gen && cached_total_frames == 0 {
                        ctrl_cb.is_playing.store(false, Ordering::Relaxed);
                    }
                    for data_chunk in data.chunks_mut(LIVE_CHUNK_FRAMES * out_ch) {
                        let chunk_frames = data_chunk.len() / out_ch;
                        if live_active {
                            for s in &mut local_live[..chunk_frames] {
                                *s = live_synth.render_sample(device_sr);
                            }
                        } else {
                            local_live[..chunk_frames].fill(0.0);
                        }

                        if let Ok(mut ring) = LIVE_RING.try_lock() {
                            ring.sample_rate = device_sr;
                            ring.active = live_active;
                            if live_active {
                                for &s in &local_live[..chunk_frames] {
                                    let wp = ring.write_pos;
                                    ring.buf[wp] = s;
                                    ring.write_pos = (wp + 1) & (LIVE_RING_LEN - 1);
                                }
                            }
                        }

                        for (fi, frame) in data_chunk.chunks_exact_mut(out_ch).enumerate() {
                            let (song_l, song_r) = if cursor.env_gain > 1e-5 {
                                cursor.env_gain = (cursor.env_gain - ramp_down).max(0.0);
                                (cursor.last_l * cursor.env_gain, cursor.last_r * cursor.env_gain)
                            } else {
                                cursor.env_gain = 0.0;
                                cursor.last_l = 0.0;
                                cursor.last_r = 0.0;
                                (0.0, 0.0)
                            };

                            let live = local_live[fi];
                            let xl = song_l + live;
                            let xr = song_r + live;
                            let yl = xl - dc_x1_l + r_dc * dc_y1_l;
                            dc_x1_l = xl;
                            dc_y1_l = yl;
                            let yr = xr - dc_x1_r + r_dc * dc_y1_r;
                            dc_x1_r = xr;
                            dc_y1_r = yr;

                            frame[0] = yl.clamp(-1.0, 1.0);
                            if out_ch > 1 {
                                frame[1] = yr.clamp(-1.0, 1.0);
                            }
                            for c in 2..out_ch {
                                frame[c] = 0.0;
                            }
                        }
                    }
                }
            },
            err_fn,
            None,
        ) {
            Ok(s) => s,
            Err(e) => {
                eprintln!("chipforge_dsp: failed to build output stream: {e}");
                ctrl.stream_started.store(false, Ordering::SeqCst);
                return;
            }
        };
        if let Err(e) = stream.play() {
            eprintln!("chipforge_dsp: failed to start output stream: {e}");
            ctrl.stream_started.store(false, Ordering::SeqCst);
            return;
        }
        loop {
            match retire_rx.recv_timeout(std::time::Duration::from_millis(250)) {
                Ok(old_arc) => drop(old_arc),
                Err(std::sync::mpsc::RecvTimeoutError::Timeout) => {}
                Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => break,
            }
        }
    });
    true
}

#[inline]
fn fade_gain_for_frame(global_f: usize, total_frames: usize, fade_in: usize, fade_out: usize) -> f32 {
    let mut g = 1.0_f32;
    if global_f < fade_in && fade_in > 0 {
        let t = global_f as f32 / fade_in as f32;
        g *= 0.5 - 0.5 * (std::f32::consts::PI * t).cos();
    }
    let fade_out_start = total_frames.saturating_sub(fade_out);
    if global_f >= fade_out_start && fade_out > 0 {
        let k = total_frames - 1 - global_f;
        let t = k as f32 / fade_out as f32;
        g *= 0.5 - 0.5 * (std::f32::consts::PI * t).cos();
    }
    g
}

pub fn load_pcm_buffer(pcm_stereo: Vec<f32>, sample_rate: u32) -> usize {
    load_pcm_buffer_with_voices(pcm_stereo, Vec::new(), sample_rate)
}

pub fn load_pcm_buffer_with_voices(
    mut pcm_stereo: Vec<f32>,
    voice_mono: Vec<Vec<i16>>,
    sample_rate: u32,
) -> usize {
    let total_frames = pcm_stereo.len() / 2;
    if total_frames > 0 {
        // 1-pole DC blocker (~10 Hz) eliminates SID/filter DC step pops
        let r_dc = 0.9985_f32;
        let mut x1_l = 0.0_f32;
        let mut y1_l = 0.0_f32;
        let mut x1_r = 0.0_f32;
        let mut y1_r = 0.0_f32;
        for f in 0..total_frames {
            let xl = pcm_stereo[f * 2];
            let yl = xl - x1_l + r_dc * y1_l;
            x1_l = xl;
            y1_l = yl;
            pcm_stereo[f * 2] = yl.clamp(-1.0, 1.0);

            let xr = pcm_stereo[f * 2 + 1];
            let yr = xr - x1_r + r_dc * y1_r;
            x1_r = xr;
            y1_r = yr;
            pcm_stereo[f * 2 + 1] = yr.clamp(-1.0, 1.0);
        }

        // Smooth S-curve fade-in (12 ms) & fade-out (20 ms) so buffer edges always meet zero cleanly
        let fade_in = ((sample_rate as f32 * 0.012) as usize).min(total_frames / 4);
        let fade_out = ((sample_rate as f32 * 0.020) as usize).min(total_frames / 4);
        for f in 0..total_frames {
            let g = fade_gain_for_frame(f, total_frames, fade_in, fade_out);
            if g < 1.0 {
                pcm_stereo[f * 2] *= g;
                pcm_stereo[f * 2 + 1] *= g;
            }
        }
    }
    PLAYER.is_playing.store(false, Ordering::SeqCst);
    PLAYER.load_epoch.fetch_add(1, Ordering::SeqCst);
    cancel_and_join_render_job();
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
    PLAYER.live_voice_mute_mask.store(0, Ordering::Relaxed);
    if let Ok(mut g) = PLAYER.buffer.lock() {
        g.data = AudioData::Static {
            samples: Arc::new(pcm_stereo),
            voice_mono: Arc::new(voice_mono),
            total_frames,
            sample_rate,
        };
    }
    PLAYER.buffer_gen.fetch_add(1, Ordering::Release);
    ensure_audio_thread_started();
    total_frames
}

const PROGRESSIVE_CHUNK_SECONDS: usize = 2;

#[derive(Clone)]
struct PlannedSidNote {
    note: SidPreviewNote,
    voice_idx: usize,
    start_frame: usize,
}

struct ActiveSidNote {
    voice_idx: usize,
    start_frame: usize,
    end_frame: usize,
    wav: Vec<f32>,
}

struct ProgressiveOutputState {
    total_frames: usize,
    fade_in: usize,
    fade_out: usize,
    dc_x1_l: f32,
    dc_y1_l: f32,
    dc_x1_r: f32,
    dc_y1_r: f32,
    v_dc_x1: [f32; MAX_SCOPE_VOICES],
    v_dc_y1: [f32; MAX_SCOPE_VOICES],
    vmix_dc_x1: [f32; MAX_SCOPE_VOICES],
    vmix_dc_y1: [f32; MAX_SCOPE_VOICES],
    used_voices: [bool; MAX_SCOPE_VOICES],
}

impl ProgressiveOutputState {
    fn new(sr: u32, total_frames: usize, used_voices: [bool; MAX_SCOPE_VOICES]) -> Self {
        Self {
            total_frames,
            fade_in: ((sr as f32 * 0.012) as usize).min(total_frames / 4),
            fade_out: ((sr as f32 * 0.020) as usize).min(total_frames / 4),
            dc_x1_l: 0.0,
            dc_y1_l: 0.0,
            dc_x1_r: 0.0,
            dc_y1_r: 0.0,
            v_dc_x1: [0.0; MAX_SCOPE_VOICES],
            v_dc_y1: [0.0; MAX_SCOPE_VOICES],
            vmix_dc_x1: [0.0; MAX_SCOPE_VOICES],
            vmix_dc_y1: [0.0; MAX_SCOPE_VOICES],
            used_voices,
        }
    }

    fn alloc_voice_chunk(&self, len: usize) -> [Vec<f32>; MAX_SCOPE_VOICES] {
        std::array::from_fn(|v| {
            if self.used_voices[v] {
                vec![0.0_f32; len]
            } else {
                Vec::new()
            }
        })
    }

    #[allow(clippy::too_many_arguments)]
    fn write_voice_chunk_i16(
        src: &[f32],
        dst: &[AtomicI16],
        chunk_start: usize,
        x1_state: &mut f32,
        y1_state: &mut f32,
        total_frames: usize,
        fade_in: usize,
        fade_out: usize,
        apply_fade: bool,
    ) {
        const R_DC: f32 = 0.9985;
        let mut x1 = *x1_state;
        let mut y1 = *y1_state;
        for (local, &x) in src.iter().enumerate() {
            let mut y = x - x1 + R_DC * y1;
            x1 = x;
            y1 = y;
            if apply_fade {
                y *= fade_gain_for_frame(chunk_start + local, total_frames, fade_in, fade_out);
            }
            let q = (y.clamp(-1.0, 1.0) * 32767.0).round() as i16;
            dst[chunk_start + local].store(q, Ordering::Relaxed);
        }
        *x1_state = x1;
        *y1_state = y1;
    }

    #[allow(clippy::too_many_arguments)]
    fn finalize_chunk(
        &mut self,
        buf: &ProgressiveAudioBuffer,
        chunk_start: usize,
        chunk_end: usize,
        chunk_pcm: &[f32],
        chunk_voice: &[Vec<f32>; MAX_SCOPE_VOICES],
        chunk_voice_mix: &[Vec<f32>; MAX_SCOPE_VOICES],
        cancel: &AtomicBool,
    ) -> bool {
        let len = chunk_end.saturating_sub(chunk_start);
        const R_DC: f32 = 0.9985;
        for local in 0..len {
            let global_f = chunk_start + local;

            let xl = chunk_pcm[local * 2];
            let mut yl = xl - self.dc_x1_l + R_DC * self.dc_y1_l;
            self.dc_x1_l = xl;
            self.dc_y1_l = yl;

            let xr = chunk_pcm[local * 2 + 1];
            let mut yr = xr - self.dc_x1_r + R_DC * self.dc_y1_r;
            self.dc_x1_r = xr;
            self.dc_y1_r = yr;

            yl = soft_limit_sample(yl);
            yr = soft_limit_sample(yr);

            let g = fade_gain_for_frame(global_f, self.total_frames, self.fade_in, self.fade_out);
            yl *= g;
            yr *= g;

            buf.samples[global_f * 2].store(yl.clamp(-1.0, 1.0).to_bits(), Ordering::Relaxed);
            buf.samples[global_f * 2 + 1].store(yr.clamp(-1.0, 1.0).to_bits(), Ordering::Relaxed);
        }

        for v in 0..MAX_SCOPE_VOICES {
            if !self.used_voices[v] {
                continue;
            }
            if !buf.voice_mono[v].is_empty() {
                Self::write_voice_chunk_i16(
                    &chunk_voice[v][..len],
                    &buf.voice_mono[v],
                    chunk_start,
                    &mut self.v_dc_x1[v],
                    &mut self.v_dc_y1[v],
                    self.total_frames,
                    self.fade_in,
                    self.fade_out,
                    false,
                );
            }
            if !buf.voice_mix_mono[v].is_empty() {
                Self::write_voice_chunk_i16(
                    &chunk_voice_mix[v][..len],
                    &buf.voice_mix_mono[v],
                    chunk_start,
                    &mut self.vmix_dc_x1[v],
                    &mut self.vmix_dc_y1[v],
                    self.total_frames,
                    self.fade_in,
                    self.fade_out,
                    true,
                );
            }
        }

        if cancel.load(Ordering::Acquire) {
            return false;
        }
        buf.buffered_frames.store(chunk_end, Ordering::Release);
        true
    }
}

struct SidChunkRenderState {
    planned: Vec<PlannedSidNote>,
    next_note_idx: usize,
    active: Vec<ActiveSidNote>,
    sr: u32,
    is_6581: bool,
    multispeed: i32,
    stereo_mode: u8,
    out: ProgressiveOutputState,
}

#[inline]
fn soft_limit_sample(x: f32) -> f32 {
    let ax = x.abs();
    if ax <= 0.90 {
        x
    } else {
        let over = (ax - 0.90) / 0.10;
        let shaped = 0.90 + 0.10 * over.tanh();
        x.signum() * shaped
    }
}

impl SidChunkRenderState {
    fn render_chunk(
        &mut self,
        buf: &ProgressiveAudioBuffer,
        chunk_start: usize,
        chunk_end: usize,
        cancel: &AtomicBool,
    ) -> bool {
        if cancel.load(Ordering::Acquire) {
            return false;
        }
        let len = chunk_end.saturating_sub(chunk_start);
        if len == 0 {
            return true;
        }

        let start_idx = self.next_note_idx;
        let mut end_idx = start_idx;
        while end_idx < self.planned.len() && self.planned[end_idx].start_frame < chunk_end {
            end_idx += 1;
        }
        self.next_note_idx = end_idx;

        if end_idx > start_idx {
            let sr = self.sr;
            let is_6581 = self.is_6581;
            let multispeed = self.multispeed;
            let total_frames = self.out.total_frames;
            let new_notes: Vec<ActiveSidNote> = self.planned[start_idx..end_idx]
                .par_iter()
                .filter_map(|pn| {
                    if cancel.load(Ordering::Relaxed) {
                        return None;
                    }
                    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
                    let f_opt = if pn.note.has_filter != 0 {
                        Some(&pn.note.filter)
                    } else {
                        None
                    };
                    let dur = if pn.note.dur_sec.is_finite() {
                        pn.note.dur_sec.max(0.02) as f64
                    } else {
                        0.02
                    };
                    let dyn_v = if pn.note.dyn_val.is_finite() {
                        pn.note.dyn_val.clamp(0.05, 1.0) as f64
                    } else {
                        0.5
                    };
                    let (wav, _) = renderer.synthesize_genome(
                        &pn.note.genome,
                        pn.note.pitch,
                        dur,
                        dyn_v,
                        1,
                        f_opt,
                        false,
                    );
                    let actual_end = pn.start_frame.saturating_add(wav.len()).min(total_frames);
                    Some(ActiveSidNote {
                        voice_idx: pn.voice_idx,
                        start_frame: pn.start_frame,
                        end_frame: actual_end,
                        wav,
                    })
                })
                .collect();
            if cancel.load(Ordering::Acquire) {
                return false;
            }
            self.active.extend(new_notes);
        }

        let mut chunk_pcm = vec![0.0_f32; len * 2];
        let mut chunk_voice = self.out.alloc_voice_chunk(len);
        let mut chunk_voice_mix = self.out.alloc_voice_chunk(len);

        let active_voices = self
            .out
            .used_voices
            .iter()
            .rposition(|&u| u)
            .map_or(0, |last| last + 1);
        let n_sids = (active_voices.clamp(1, MAX_SCOPE_VOICES) + 2) / 3;
        let preview_chip_scale = compute_chip_scale(n_sids, self.stereo_mode);
        for an in &self.active {
            let ov_start = an.start_frame.max(chunk_start);
            let ov_end = an.end_frame.min(chunk_end);
            if ov_start >= ov_end {
                continue;
            }
            let (gl, gr) = vice_chip_gains(an.voice_idx, self.stereo_mode);
            let has_v = an.voice_idx < MAX_SCOPE_VOICES && self.out.used_voices[an.voice_idx];
            for f in ov_start..ov_end {
                let s = an.wav[f - an.start_frame];
                let local = f - chunk_start;
                let scaled = s * preview_chip_scale;
                chunk_pcm[local * 2] += scaled * gl;
                chunk_pcm[local * 2 + 1] += scaled * gr;
                if has_v {
                    chunk_voice[an.voice_idx][local] += s;
                    chunk_voice_mix[an.voice_idx][local] += scaled;
                }
            }
        }

        self.active.retain(|an| an.end_frame > chunk_end);
        self.out.finalize_chunk(
            buf,
            chunk_start,
            chunk_end,
            &chunk_pcm,
            &chunk_voice,
            &chunk_voice_mix,
            cancel,
        )
    }
}

struct RenderDoneGuard(Arc<ProgressiveAudioBuffer>);

impl Drop for RenderDoneGuard {
    fn drop(&mut self) {
        self.0.render_done.store(true, Ordering::Release);
    }
}

fn begin_progressive_player_session() -> u64 {
    PLAYER.is_playing.store(false, Ordering::SeqCst);
    let my_epoch = PLAYER.load_epoch.fetch_add(1, Ordering::SeqCst) + 1;
    cancel_and_join_render_job();
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
    PLAYER.live_voice_mute_mask.store(0, Ordering::Relaxed);
    my_epoch
}

fn alloc_voice_i16_buffers(
    used_voices: [bool; MAX_SCOPE_VOICES],
    total_frames: usize,
) -> Vec<Vec<AtomicI16>> {
    (0..MAX_SCOPE_VOICES)
        .map(|v| {
            if used_voices[v] {
                let mut vec = Vec::with_capacity(total_frames);
                vec.resize_with(total_frames, || AtomicI16::new(0));
                vec
            } else {
                Vec::new()
            }
        })
        .collect()
}

fn alloc_progressive_buffer(
    sr: u32,
    total_frames: usize,
    used_voices: [bool; MAX_SCOPE_VOICES],
    track_ctrl: bool,
) -> Option<Arc<ProgressiveAudioBuffer>> {
    let total_samples = total_frames.checked_mul(2)?;
    let mut samples = Vec::with_capacity(total_samples);
    samples.resize_with(total_samples, || AtomicU32::new(0));
    let voice_mono = alloc_voice_i16_buffers(used_voices, total_frames);
    let voice_mix_mono = alloc_voice_i16_buffers(used_voices, total_frames);
    let ctrl_blocks = if track_ctrl { total_frames.div_ceil(CTRL_STRIDE) } else { 0 };
    let voice_ctrl: Vec<Vec<AtomicU8>> = (0..MAX_SCOPE_VOICES)
        .map(|v| {
            if track_ctrl && used_voices[v] {
                let mut vec = Vec::with_capacity(ctrl_blocks);
                vec.resize_with(ctrl_blocks, || AtomicU8::new(0));
                vec
            } else {
                Vec::new()
            }
        })
        .collect();
    let chip_regs: Vec<Vec<[AtomicU8; 25]>> = (0..MAX_SID_CHIPS)
        .map(|c| {
            let chip_used = (0..3).any(|v| used_voices[c * 3 + v]);
            if track_ctrl && chip_used {
                let mut vec = Vec::with_capacity(ctrl_blocks);
                vec.resize_with(ctrl_blocks, || std::array::from_fn(|_| AtomicU8::new(0)));
                vec
            } else {
                Vec::new()
            }
        })
        .collect();

    Some(Arc::new(ProgressiveAudioBuffer {
        samples,
        voice_mono,
        voice_mix_mono,
        voice_ctrl,
        chip_regs,
        buffered_frames: AtomicUsize::new(0),
        render_done: AtomicBool::new(false),
        total_frames,
        sample_rate: sr,
    }))
}

fn launch_progressive_render<F>(
    sr: u32,
    total_frames: usize,
    my_epoch: u64,
    prog_buf: Arc<ProgressiveAudioBuffer>,
    mut render_chunk: F,
) -> usize
where
    F: FnMut(&ProgressiveAudioBuffer, usize, usize, &AtomicBool) -> bool + Send + 'static,
{
    let chunk_frames = (sr as usize) * PROGRESSIVE_CHUNK_SECONDS;
    let initial_end = chunk_frames.min(total_frames);
    let no_cancel = AtomicBool::new(false);
    let _ = render_chunk(&prog_buf, 0, initial_end, &no_cancel);

    if initial_end >= total_frames {
        prog_buf.render_done.store(true, Ordering::Release);
    }

    if let Ok(mut g) = PLAYER.buffer.lock() {
        g.data = AudioData::Progressive(Arc::clone(&prog_buf));
    }
    PLAYER.buffer_gen.fetch_add(1, Ordering::Release);

    if initial_end < total_frames {
        if PLAYER.load_epoch.load(Ordering::SeqCst) == my_epoch {
            let cancel = Arc::new(AtomicBool::new(false));
            let cancel_bg = Arc::clone(&cancel);
            let buf_bg = Arc::clone(&prog_buf);
            let handle = std::thread::spawn(move || {
                let _done_guard = RenderDoneGuard(Arc::clone(&buf_bg));
                let mut cur = initial_end;
                while cur < total_frames {
                    if cancel_bg.load(Ordering::Acquire) {
                        break;
                    }
                    let next = (cur + chunk_frames).min(total_frames);
                    if !render_chunk(&buf_bg, cur, next, &cancel_bg) {
                        break;
                    }
                    cur = next;
                }
            });
            if let Ok(mut job_guard) = PLAYER.render_job.lock() {
                if PLAYER.load_epoch.load(Ordering::SeqCst) == my_epoch {
                    *job_guard = Some(RenderJob {
                        cancel,
                        handle: Some(handle),
                    });
                } else {
                    cancel.store(true, Ordering::SeqCst);
                    let _ = handle.join();
                }
            }
        } else {
            prog_buf.render_done.store(true, Ordering::Release);
        }
    }

    ensure_audio_thread_started();
    total_frames
}

/// Progressively renders a SID preview: renders the first ~2 seconds synchronously so playback
/// can start immediately, then renders remaining ~2s chunks sequentially on a background thread
/// while updating `buffered_frames`. Returns `total_frames`.
pub fn load_sid_preview_voices_progressive(
    notes: &[SidPreviewNote],
    voice_indices: &[u8],
    sample_rate: u32,
    is_6581: bool,
    multispeed: i32,
) -> usize {
    let sr = sample_rate.max(22050);
    if notes.is_empty() {
        return load_pcm_buffer(Vec::new(), sr);
    }

    let my_epoch = begin_progressive_player_session();
    PLAYER.live_voice_mute_mask.store(0, Ordering::Relaxed);
    let renderer = FastGt2SidRenderer::new(sr, is_6581, multispeed);
    let mut planned = Vec::with_capacity(notes.len());
    let mut used_voices = [false; MAX_SCOPE_VOICES];
    let mut total_frames = 1usize;

    for (idx, &n) in notes.iter().enumerate() {
        let start_sec = if n.start_sec.is_finite() {
            n.start_sec.max(0.0) as f64
        } else {
            0.0
        };
        let dur_sec = if n.dur_sec.is_finite() {
            n.dur_sec.max(0.02) as f64
        } else {
            0.02
        };
        let start_frame = (start_sec * sr as f64).round() as usize;
        let total_sec = dur_sec + 0.45;
        let n_frames = ((total_sec * renderer.eff_fps).round() as usize).max(6);
        let wav_len = n_frames * renderer.samples_per_frame;
        let end_frame = start_frame.saturating_add(wav_len);
        let v_idx = voice_indices.get(idx).copied().unwrap_or(0) as usize;
        if v_idx < MAX_SCOPE_VOICES {
            used_voices[v_idx] = true;
        }
        total_frames = total_frames.max(end_frame);
        planned.push(PlannedSidNote {
            note: n,
            voice_idx: v_idx,
            start_frame,
        });
    }

    let Some(prog_buf) = alloc_progressive_buffer(sr, total_frames, used_voices, false) else {
        return load_pcm_buffer(Vec::new(), sr);
    };

    planned.sort_by_key(|p| p.start_frame);

    let mut state = SidChunkRenderState {
        planned,
        next_note_idx: 0,
        active: Vec::new(),
        sr,
        is_6581,
        multispeed,
        stereo_mode: VICE_STEREO_MODE.load(Ordering::Relaxed),
        out: ProgressiveOutputState::new(sr, total_frames, used_voices),
    };

    launch_progressive_render(sr, total_frames, my_epoch, prog_buf, move |buf, s, e, c| {
        state.render_chunk(buf, s, e, c)
    })
}

const GT2_NOTE_MIN: u8 = 0x60;
const GT2_NOTE_MAX: u8 = 0xBC;
const GT2_NOTE_KEYOFF: u8 = 0xBE;
const GT2_NOTE_KEYON: u8 = 0xBF;

const GT2_CMD_NONE: u8 = 0x00;
const GT2_CMD_PORTA_UP: u8 = 0x01;
const GT2_CMD_PORTA_DOWN: u8 = 0x02;
const GT2_CMD_TONE_PORTA: u8 = 0x03;
const GT2_CMD_VIBRATO: u8 = 0x04;
const GT2_CMD_SET_AD: u8 = 0x05;
const GT2_CMD_SET_SR: u8 = 0x06;
const GT2_CMD_SET_WAVE: u8 = 0x07;
const GT2_CMD_SET_WAVE_PTR: u8 = 0x08;
const GT2_CMD_SET_PULSE_PTR: u8 = 0x09;
const GT2_CMD_SET_FILTER_PTR: u8 = 0x0A;
const GT2_CMD_STOP_FILTER: u8 = 0x0B;
const GT2_CMD_SET_FILTER_CUTOFF: u8 = 0x0C;
const GT2_CMD_SET_MASTER_VOL: u8 = 0x0D;
const GT2_CMD_NOTE_DELAY: u8 = 0x10;
const GT2_CMD_NOTE_CUT: u8 = 0x11;

#[derive(Clone, Copy)]
pub(crate) struct RowSchedule {
    pub(crate) start_sample: usize,
    pub(crate) end_sample: usize,
    pub(crate) n_ticks: usize,
}

#[derive(Clone)]
struct ChannelPlayerState {
    active_inst: u8,
    note: i32,
    last_note: i32,
    freq: u16,
    target_freq: u16,
    gate: u8,
    wave: u8,
    ad: u8,
    sr: u8,
    pulse: u16,
    pulsetime: u8,
    pt_ptr: usize,
    wt_ptr: usize,
    wavetime: u8,
    st_ptr: usize,
    vibtime: u8,
    vibdelay: u8,
    porta_speed: i32,
    arp_offset: i32,
    cmd: u8,
    cmd_data: u8,
    muted: bool,
}

impl ChannelPlayerState {
    fn new(default_inst: u8, muted: bool) -> Self {
        Self {
            active_inst: default_inst,
            note: 48,
            last_note: 48,
            freq: gt2_note_to_freq_word(48),
            target_freq: gt2_note_to_freq_word(48),
            gate: 0xFE,
            // Exact GT2 hardware cold-start parity (gplay.c:195: cptr->wave = 0).
            wave: 0x00,
            ad: 0x09,
            sr: 0xA6,
            pulse: 0x0800,
            pulsetime: 0,
            pt_ptr: 0,
            wt_ptr: 0,
            wavetime: 0,
            st_ptr: 0,
            vibtime: 0,
            vibdelay: 0,
            porta_speed: 0,
            arp_offset: 0,
            cmd: GT2_CMD_NONE,
            cmd_data: 0,
            muted,
        }
    }
}

pub(crate) struct ChipPlayerState {
    pub(crate) sid: StatefulSidChip,
    channels: [ChannelPlayerState; 3],
    ft_ptr: usize,
    filttime: u8,
    filt_cutoff: u8,
    filt_res: u8,
    filt_mask: u8,
    filt_mode: u8,
    pub(crate) master_vol: u8,
}

impl ChipPlayerState {
    fn new(is_6581: bool, sr: u32, default_inst: u8, muted_mask: u16, chip_idx: usize) -> Self {
        Self::new_with_options(is_6581, sr, default_inst, muted_mask, chip_idx, false)
    }

    pub(crate) fn new_with_options(
        is_6581: bool,
        sr: u32,
        default_inst: u8,
        muted_mask: u16,
        chip_idx: usize,
        aa_decimation: bool,
    ) -> Self {
        let base = chip_idx * 3;
        Self {
            sid: StatefulSidChip::new(is_6581, sr, aa_decimation),
            channels: [
                ChannelPlayerState::new(default_inst, (muted_mask & (1 << base)) != 0),
                ChannelPlayerState::new(default_inst, (muted_mask & (1 << (base + 1))) != 0),
                ChannelPlayerState::new(default_inst, (muted_mask & (1 << (base + 2))) != 0),
            ],
            ft_ptr: 0,
            filttime: 0,
            filt_cutoff: 0xFF,
            filt_res: 0,
            filt_mask: 0,
            filt_mode: 0,
            master_vol: 15,
        }
    }
}

pub(crate) struct ChipChunkRenderState {
    pub(crate) chips: Vec<ChipPlayerState>,
    total_rows: usize,
    rows: Vec<NativeTrackerPreviewRow>,
    insts: Vec<NativeTrackerPreviewInst>,
    wt_l: Vec<u8>,
    wt_r: Vec<u8>,
    pt_l: Vec<u8>,
    pt_r: Vec<u8>,
    ft_l: Vec<u8>,
    ft_r: Vec<u8>,
    st_l: Vec<u8>,
    st_r: Vec<u8>,
    pub(crate) row_schedule: Vec<RowSchedule>,
    cur_row: usize,
    cur_tick: usize,
    cur_sample: usize,
    tick_prepared: bool,
    stereo_mode: u8,
    pub(crate) chip_scale: f32,
    out: ProgressiveOutputState,
}

#[inline]
pub(crate) fn calc_gt2_stbl_speed(ptr_1based: u8, last_note: i32, st_l: &[u8], st_r: &[u8]) -> i32 {
    if ptr_1based == 0 {
        return 0;
    }
    let idx = (ptr_1based as usize) - 1;
    if idx >= st_l.len() || idx >= st_r.len() {
        return 0;
    }
    let l = st_l[idx];
    let r = st_r[idx];
    if (l & 0x80) != 0 {
        let n0 = last_note.clamp(0, 95);
        let n1 = (n0 + 1).clamp(0, 95);
        let diff = (gt2_note_to_freq_word(n1) as i32 - gt2_note_to_freq_word(n0) as i32).max(0) as u32;
        diff.checked_shr(r as u32).unwrap_or(0) as i32
    } else {
        ((l as i32) << 8) | (r as i32)
    }
}

#[inline]
pub(crate) fn calc_gt2_vibrato_speed(last_note: i32, l: u8, r: u8) -> (u8, i32) {
    let vib_cmp = l & 0x7F;
    let speed = if (l & 0x80) != 0 {
        let n0 = last_note.clamp(0, 95);
        let n1 = (n0 + 1).clamp(0, 95);
        let diff = (gt2_note_to_freq_word(n1) as i32 - gt2_note_to_freq_word(n0) as i32).max(0) as u32;
        diff.checked_shr(r as u32).unwrap_or(0) as i32
    } else {
        r as i32
    };
    (vib_cmp, speed)
}

#[inline]
pub(crate) fn step_gt2_vibrato_freq(
    freq: i32,
    vib_time: &mut u8,
    vib_cmp: u8,
    speed: i32,
) -> i32 {
    if *vib_time < 0x80 && *vib_time > vib_cmp {
        *vib_time ^= 0xFF;
    }
    *vib_time = vib_time.wrapping_add(0x02);
    if (*vib_time & 0x01) != 0 {
        (freq - speed).clamp(0, 0xFFFF)
    } else {
        (freq + speed).clamp(0, 0xFFFF)
    }
}

#[inline]
fn step_gt2_vibrato(ch: &mut ChannelPlayerState, ptr_1based: usize, st_l: &[u8], st_r: &[u8]) {
    if ptr_1based == 0 || ptr_1based > st_l.len() || ptr_1based > st_r.len() {
        return;
    }
    let l = st_l[ptr_1based - 1];
    let r = st_r[ptr_1based - 1];
    let (vib_cmp, speed) = calc_gt2_vibrato_speed(ch.last_note, l, r);
    ch.freq = step_gt2_vibrato_freq(ch.freq as i32, &mut ch.vibtime, vib_cmp, speed) as u16;
}

#[inline]
fn step_gt2_toneporta(ch: &mut ChannelPlayerState, ptr_1based: u8, st_l: &[u8], st_r: &[u8]) {
    let spd = calc_gt2_stbl_speed(ptr_1based, ch.last_note, st_l, st_r);
    if ch.freq < ch.target_freq {
        ch.freq = (ch.freq as i32 + spd)
            .min(ch.target_freq as i32)
            .clamp(0, 0xFFFF) as u16;
    } else if ch.freq > ch.target_freq {
        ch.freq = (ch.freq as i32 - spd)
            .max(ch.target_freq as i32)
            .clamp(0, 0xFFFF) as u16;
    }
}

#[inline]
fn resolve_table_jump(ptr: &mut usize, tbl_l: &[u8], tbl_r: &[u8]) {
    let len = tbl_l.len().min(tbl_r.len());
    for _ in 0..4 {
        if *ptr == 0 || *ptr > len {
            *ptr = 0;
            return;
        }
        if tbl_l[*ptr - 1] == 0xFF {
            let target = tbl_r[*ptr - 1] as usize;
            if target == 0 || target > len {
                *ptr = 0;
                return;
            }
            *ptr = target;
        } else {
            return;
        }
    }
    *ptr = 0;
}

impl ChipChunkRenderState {
    fn get_inst(&self, inst_id: u8) -> NativeTrackerPreviewInst {
        if inst_id >= 1 && (inst_id as usize) <= self.insts.len() {
            self.insts[inst_id as usize - 1]
        } else if let Some(&first) = self.insts.first() {
            first
        } else {
            NativeTrackerPreviewInst {
                ad: 0x09,
                sr: 0xA6,
                gate_timer: 0x02,
                first_wave: 0x09,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 0,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            }
        }
    }

    fn exec_wtbl(&mut self, chip_idx: usize, v_idx: usize) -> bool {
        let mut skip_tickn = false;
        let wt_len = self.wt_l.len().min(self.wt_r.len());
        let ch = &mut self.chips[chip_idx].channels[v_idx];
        resolve_table_jump(&mut ch.wt_ptr, &self.wt_l, &self.wt_r);
        if ch.wt_ptr == 0 || ch.wt_ptr > wt_len {
            return false;
        }

        let idx = ch.wt_ptr - 1;
        let mut wave_b = self.wt_l[idx];
        let note_b = self.wt_r[idx];
        if wave_b >= 0xF0 {
            let cmd_num = wave_b & 0x0F;
            let last_note = ch.last_note;
            match cmd_num {
                0x01 => {
                    let spd = calc_gt2_stbl_speed(note_b, last_note, &self.st_l, &self.st_r);
                    self.chips[chip_idx].channels[v_idx].porta_speed = spd;
                }
                0x02 => {
                    let spd = calc_gt2_stbl_speed(note_b, last_note, &self.st_l, &self.st_r);
                    self.chips[chip_idx].channels[v_idx].porta_speed = -spd;
                }
                0x03 if note_b > 0 => {
                    let ch = &mut self.chips[chip_idx].channels[v_idx];
                    step_gt2_toneporta(ch, note_b, &self.st_l, &self.st_r);
                }
                0x04 => {
                    let ch = &mut self.chips[chip_idx].channels[v_idx];
                    if note_b == 0 {
                        ch.st_ptr = 0;
                        ch.vibtime = 0;
                        ch.vibdelay = 0;
                    } else {
                        step_gt2_vibrato(ch, note_b as usize, &self.st_l, &self.st_r);
                        skip_tickn = true;
                    }
                }
                0x05 => self.chips[chip_idx].channels[v_idx].ad = note_b,
                0x06 => self.chips[chip_idx].channels[v_idx].sr = note_b,
                0x07 => self.chips[chip_idx].channels[v_idx].wave = note_b,
                0x08 => {
                    let ch = &mut self.chips[chip_idx].channels[v_idx];
                    ch.wt_ptr = note_b as usize;
                    ch.wavetime = 0;
                }
                0x09 => {
                    let ch = &mut self.chips[chip_idx].channels[v_idx];
                    ch.pt_ptr = note_b as usize;
                    ch.pulsetime = 0;
                }
                0x0A => {
                    self.chips[chip_idx].ft_ptr = note_b as usize;
                    self.chips[chip_idx].filttime = 0;
                }
                0x0B => {
                    let chip = &mut self.chips[chip_idx];
                    if note_b == 0 {
                        chip.ft_ptr = 0;
                        chip.filttime = 0;
                        chip.filt_mask = 0;
                        chip.filt_res = 0;
                    } else {
                        chip.filt_res = (note_b >> 4) & 0x0F;
                        chip.filt_mask = note_b & 0x07;
                    }
                }
                0x0C => {
                    self.chips[chip_idx].filt_cutoff = note_b;
                }
                0x0D => {
                    self.chips[chip_idx].master_vol = note_b & 0x0F;
                }
                _ => {}
            }
            let ch = &mut self.chips[chip_idx].channels[v_idx];
            if cmd_num != 0x08 {
                ch.wt_ptr += 1;
            }
            if ch.wt_ptr >= 1 && ch.wt_ptr <= wt_len && self.wt_l[ch.wt_ptr - 1] == 0xFF {
                resolve_table_jump(&mut ch.wt_ptr, &self.wt_l, &self.wt_r);
            }
        } else {
            if wave_b > 0x0F {
                ch.wave = if wave_b < 0xE0 { wave_b } else { wave_b & 0x0F };
            } else if ch.wavetime != wave_b {
                ch.wavetime = ch.wavetime.wrapping_add(1);
                wave_b = 0xFF;
            }
            if wave_b != 0xFF {
                ch.wavetime = 0;
                ch.wt_ptr += 1;
                if ch.wt_ptr <= wt_len && self.wt_l[ch.wt_ptr - 1] == 0xFF {
                    resolve_table_jump(&mut ch.wt_ptr, &self.wt_l, &self.wt_r);
                }
                if note_b != 0x80 {
                    let eff_n = if note_b < 0x80 {
                        ((ch.note + note_b as i32) & 0x7F).min(95)
                    } else {
                        ((note_b as i32) & 0x7F).min(95)
                    };
                    ch.freq = gt2_note_to_freq_word(eff_n);
                    ch.vibtime = 0;
                    ch.last_note = eff_n;
                    ch.arp_offset = 0;
                    skip_tickn = true;
                }
            }
        }
        skip_tickn
    }

    fn exec_ptbl(&mut self, chip_idx: usize, v_idx: usize) {
        let pt_len = self.pt_l.len().min(self.pt_r.len());
        let ch = &mut self.chips[chip_idx].channels[v_idx];
        resolve_table_jump(&mut ch.pt_ptr, &self.pt_l, &self.pt_r);
        if ch.pt_ptr == 0 || ch.pt_ptr > pt_len {
            return;
        }
        if ch.pulsetime == 0 {
            let b_l = self.pt_l[ch.pt_ptr - 1];
            let b_r = self.pt_r[ch.pt_ptr - 1];
            if b_l >= 0x80 {
                ch.pulse = (((b_l & 0x0F) as u16) << 8) | (b_r as u16);
                ch.pt_ptr += 1;
            } else {
                ch.pulsetime = b_l;
            }
        }
        if ch.pulsetime > 0 && ch.pt_ptr >= 1 && ch.pt_ptr <= pt_len {
            let spd = self.pt_r[ch.pt_ptr - 1] as i32;
            let delta = if spd < 0x80 { spd } else { spd - 0x100 };
            ch.pulse = ((ch.pulse as i32 + delta) & 0x0FFF) as u16;
            ch.pulsetime -= 1;
            if ch.pulsetime == 0 {
                ch.pt_ptr += 1;
            }
        }
    }

    fn exec_ftbl(&mut self, chip_idx: usize) {
        let ft_len = self.ft_l.len().min(self.ft_r.len());
        let chip = &mut self.chips[chip_idx];
        resolve_table_jump(&mut chip.ft_ptr, &self.ft_l, &self.ft_r);
        if chip.ft_ptr >= 1 && chip.ft_ptr <= ft_len {
            if chip.filttime == 0 {
                let b_l = self.ft_l[chip.ft_ptr - 1];
                let b_r = self.ft_r[chip.ft_ptr - 1];
                if b_l >= 0x80 {
                    chip.filt_mode = b_l & 0x70;
                    chip.filt_res = (b_r >> 4) & 0x0F;
                    chip.filt_mask = b_r & 0x07;
                    chip.ft_ptr += 1;
                    if chip.ft_ptr <= ft_len && self.ft_l[chip.ft_ptr - 1] == 0x00 {
                        chip.filt_cutoff = self.ft_r[chip.ft_ptr - 1];
                        chip.ft_ptr += 1;
                    }
                } else if b_l == 0x00 {
                    chip.filt_cutoff = b_r;
                    chip.ft_ptr += 1;
                } else {
                    chip.filttime = b_l;
                }
            }
            if chip.filttime > 0 && chip.ft_ptr >= 1 && chip.ft_ptr <= ft_len {
                chip.filt_cutoff = chip.filt_cutoff.wrapping_add(self.ft_r[chip.ft_ptr - 1]);
                chip.filttime -= 1;
                if chip.filttime == 0 {
                    chip.ft_ptr += 1;
                }
            }
        }
        chip.sid.write_hw_filter_d418(
            chip.filt_mask,
            0x00,
            chip.filt_cutoff,
            chip.filt_res,
            (chip.filt_mode & 0x70) | (chip.master_vol & 0x0F),
        );
    }

    fn trigger_row_note(&mut self, c_idx: usize, v_idx: usize, row: NativeTrackerPreviewRow) -> bool {
        let mut run_wtbl = true;
        if (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&row.note) {
            let gt_note = (row.note - GT2_NOTE_MIN) as i32;
            if row.cmd == GT2_CMD_TONE_PORTA {
                let target_f = gt2_note_to_freq_word(gt_note);
                let ch = &mut self.chips[c_idx].channels[v_idx];
                ch.target_freq = target_f;
                ch.note = gt_note;
                ch.last_note = gt_note;
                ch.arp_offset = 0;
                ch.gate = 0xFF;
                if row.data == 0 {
                    ch.freq = target_f;
                }
            } else {
                let active_inst = self.chips[c_idx].channels[v_idx].active_inst;
                let inst = self.get_inst(active_inst);
                let freq_w = gt2_note_to_freq_word(gt_note);
                let ch = &mut self.chips[c_idx].channels[v_idx];
                ch.note = gt_note;
                ch.last_note = gt_note;
                ch.freq = freq_w;
                ch.target_freq = freq_w;
                ch.ad = inst.ad;
                ch.sr = inst.sr;
                ch.vibdelay = inst.vib_delay;
                ch.vibtime = 0;
                ch.st_ptr = inst.st_ptr as usize;
                ch.wt_ptr = inst.wt_ptr as usize;
                ch.wavetime = 0;
                ch.pt_ptr = inst.pt_ptr as usize;
                ch.pulsetime = 0;
                ch.porta_speed = 0;
                ch.arp_offset = 0;

                if inst.first_wave >= 0xFE {
                    ch.gate = inst.first_wave;
                } else if inst.first_wave > 0 {
                    ch.wave = inst.first_wave;
                    ch.gate = 0xFF;
                    if ch.wt_ptr > 0 {
                        run_wtbl = false;
                    }
                } else {
                    ch.gate = 0xFF;
                }

                if inst.ft_ptr > 0 {
                    self.chips[c_idx].ft_ptr = inst.ft_ptr as usize;
                    self.chips[c_idx].filttime = 0;
                }
            }
        } else if row.note == GT2_NOTE_KEYOFF {
            self.chips[c_idx].channels[v_idx].gate = 0xFE;
        } else if row.note == GT2_NOTE_KEYON {
            self.chips[c_idx].channels[v_idx].gate = 0xFF;
        }
        run_wtbl
    }

    fn apply_pre_note_hr(
        &mut self,
        c_idx: usize,
        v_idx: usize,
        target_row: NativeTrackerPreviewRow,
        remaining_ticks_until_note: usize,
    ) {
        if (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&target_row.note)
            && target_row.cmd != GT2_CMD_TONE_PORTA
        {
            let next_inst_id = if target_row.inst > 0 {
                target_row.inst
            } else {
                self.chips[c_idx].channels[v_idx].active_inst
            };
            let next_gt = self.get_inst(next_inst_id).gate_timer;
            let hr_ticks = (next_gt & 0x3F) as usize;
            let no_gate_off = (next_gt & 0x40) != 0;
            let no_hr = (next_gt & 0x80) != 0;
            if hr_ticks > 0 && remaining_ticks_until_note <= hr_ticks {
                let ch = &mut self.chips[c_idx].channels[v_idx];
                if !no_hr {
                    ch.gate = 0xFE;
                    ch.ad = 0x00;
                    ch.sr = 0x00;
                } else if !no_gate_off {
                    ch.gate = 0xFE;
                }
            }
        }
    }

    fn apply_next_row_pre_note_hr(
        &mut self,
        c_idx: usize,
        v_idx: usize,
        global_ch: usize,
        row_idx: usize,
        tick_in_row: usize,
        row_n_ticks: usize,
    ) {
        if row_idx + 1 < self.total_rows {
            let next_row = self.rows[global_ch * self.total_rows + (row_idx + 1)];
            if !(next_row.cmd == GT2_CMD_NOTE_DELAY && next_row.data > 0) {
                let next_gt = self.get_inst(if next_row.inst > 0 {
                    next_row.inst
                } else {
                    self.chips[c_idx].channels[v_idx].active_inst
                }).gate_timer;
                let hr_ticks = (next_gt & 0x3F) as usize;
                if row_n_ticks > hr_ticks {
                    self.apply_pre_note_hr(c_idx, v_idx, next_row, row_n_ticks - tick_in_row);
                }
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) fn new_offline(
        chips: Vec<ChipPlayerState>,
        total_rows: usize,
        rows: Vec<NativeTrackerPreviewRow>,
        insts: Vec<NativeTrackerPreviewInst>,
        wt_l: Vec<u8>,
        wt_r: Vec<u8>,
        pt_l: Vec<u8>,
        pt_r: Vec<u8>,
        ft_l: Vec<u8>,
        ft_r: Vec<u8>,
        st_l: Vec<u8>,
        st_r: Vec<u8>,
        row_schedule: Vec<RowSchedule>,
        sr: u32,
        stereo_mode: u8,
        chip_scale: f32,
    ) -> Self {
        Self {
            chips,
            total_rows,
            rows,
            insts,
            wt_l,
            wt_r,
            pt_l,
            pt_r,
            ft_l,
            ft_r,
            st_l,
            st_r,
            row_schedule,
            cur_row: 0,
            cur_tick: 0,
            cur_sample: 0,
            tick_prepared: false,
            stereo_mode,
            chip_scale,
            out: ProgressiveOutputState::new(sr, 0, [false; MAX_SCOPE_VOICES]),
        }
    }

    pub(crate) fn step_gt2_tick(&mut self, row_idx: usize, tick_in_row: usize, row_n_ticks: usize) {
        let num_chips = self.chips.len();
        for c_idx in 0..num_chips {
            for v_idx in 0..3 {
                let global_ch = c_idx * 3 + v_idx;
                let row = self.rows[global_ch * self.total_rows + row_idx];
                let mut run_wtbl = true;
                let is_delayed_row = row.cmd == GT2_CMD_NOTE_DELAY && row.data > 0;
                let delay_ticks = row.data as usize;

                if tick_in_row == 0 {
                    let prev_cmd = self.chips[c_idx].channels[v_idx].cmd;
                    let prev_cmd_data = self.chips[c_idx].channels[v_idx].cmd_data;
                    let triggers_now = !is_delayed_row && (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&row.note);
                    if prev_cmd == GT2_CMD_NONE
                        && prev_cmd_data != 0
                        && (!triggers_now || row.cmd == GT2_CMD_TONE_PORTA)
                    {
                        let ch = &mut self.chips[c_idx].channels[v_idx];
                        let base_n = ch.note.clamp(0, 95);
                        ch.freq = gt2_note_to_freq_word(base_n);
                        ch.last_note = base_n;
                        ch.arp_offset = 0;
                    }

                    self.chips[c_idx].channels[v_idx].cmd = row.cmd;
                    self.chips[c_idx].channels[v_idx].cmd_data = row.data;

                    if !is_delayed_row {
                        if row.inst > 0 {
                            self.chips[c_idx].channels[v_idx].active_inst = row.inst;
                        }
                        run_wtbl = self.trigger_row_note(c_idx, v_idx, row);
                    } else if delay_ticks > 0 && delay_ticks < row_n_ticks {
                        self.apply_pre_note_hr(c_idx, v_idx, row, delay_ticks - tick_in_row);
                    }

                    // Tick-0 pattern commands
                    match row.cmd {
                        GT2_CMD_SET_AD => self.chips[c_idx].channels[v_idx].ad = row.data,
                        GT2_CMD_SET_SR => self.chips[c_idx].channels[v_idx].sr = row.data,
                        GT2_CMD_SET_WAVE_PTR => {
                            let ch = &mut self.chips[c_idx].channels[v_idx];
                            ch.wt_ptr = row.data as usize;
                            ch.wavetime = 0;
                        }
                        GT2_CMD_SET_PULSE_PTR => {
                            let ch = &mut self.chips[c_idx].channels[v_idx];
                            ch.pt_ptr = row.data as usize;
                            ch.pulsetime = 0;
                        }
                        GT2_CMD_SET_FILTER_PTR => {
                            let chip = &mut self.chips[c_idx];
                            if row.data == 0 {
                                chip.ft_ptr = 0;
                                chip.filttime = 0;
                                chip.filt_mask = 0;
                                chip.filt_mode = 0;
                            } else {
                                chip.ft_ptr = row.data as usize;
                                chip.filttime = 0;
                            }
                        }
                        GT2_CMD_STOP_FILTER => {
                            let chip = &mut self.chips[c_idx];
                            if row.data == 0 {
                                chip.ft_ptr = 0;
                                chip.filttime = 0;
                                chip.filt_mask = 0;
                                chip.filt_mode = 0;
                                chip.filt_res = 0;
                            } else {
                                chip.filt_res = (row.data >> 4) & 0x0F;
                                chip.filt_mask = row.data & 0x07;
                            }
                        }
                        GT2_CMD_SET_FILTER_CUTOFF => {
                            self.chips[c_idx].filt_cutoff = row.data;
                        }
                        GT2_CMD_SET_MASTER_VOL => {
                            self.chips[c_idx].master_vol = row.data & 0x0F;
                        }
                        _ => {}
                    }
                } else if is_delayed_row && delay_ticks < row_n_ticks {
                    if tick_in_row == delay_ticks {
                        if row.inst > 0 {
                            self.chips[c_idx].channels[v_idx].active_inst = row.inst;
                        }
                        run_wtbl = self.trigger_row_note(c_idx, v_idx, row);
                    } else if tick_in_row < delay_ticks {
                        self.apply_pre_note_hr(c_idx, v_idx, row, delay_ticks - tick_in_row);
                    } else {
                        self.apply_next_row_pre_note_hr(
                            c_idx,
                            v_idx,
                            global_ch,
                            row_idx,
                            tick_in_row,
                            row_n_ticks,
                        );
                    }
                } else {
                    // Pre-note Hard Restart / gate-off window before next row's note
                    self.apply_next_row_pre_note_hr(
                        c_idx,
                        v_idx,
                        global_ch,
                        row_idx,
                        tick_in_row,
                        row_n_ticks,
                    );
                }

                let skip_tickn = if run_wtbl {
                    self.exec_wtbl(c_idx, v_idx)
                } else {
                    false
                };
                if tick_in_row == 0 && row.cmd == GT2_CMD_SET_WAVE {
                    // Explicit 7xx waveform on tick 0 takes precedence over tick-0 exec_wtbl wave writes
                    self.chips[c_idx].channels[v_idx].wave = row.data;
                }

                let is_inline_arp = self.chips[c_idx].channels[v_idx].cmd == GT2_CMD_NONE
                    && self.chips[c_idx].channels[v_idx].cmd_data != 0;
                if is_inline_arp {
                    let ch = &mut self.chips[c_idx].channels[v_idx];
                    let semi_off = match tick_in_row % 3 {
                        1 => (ch.cmd_data >> 4) as i32,
                        2 => (ch.cmd_data & 0x0F) as i32,
                        _ => 0,
                    };
                    if semi_off != ch.arp_offset {
                        let base_n = ch.last_note.clamp(0, 95);
                        let prev_arp_n = (base_n + ch.arp_offset).clamp(0, 95);
                        let new_arp_n = (base_n + semi_off).clamp(0, 95);
                        let freq_delta =
                            ch.freq as i32 - gt2_note_to_freq_word(prev_arp_n) as i32;
                        ch.freq = (gt2_note_to_freq_word(new_arp_n) as i32 + freq_delta)
                            .clamp(0, 0xFFFF) as u16;
                        ch.arp_offset = semi_off;
                    }
                }

                if tick_in_row > 0 && !skip_tickn {
                    let ch = &mut self.chips[c_idx].channels[v_idx];
                    if ch.porta_speed != 0 {
                        ch.freq = (ch.freq as i32 + ch.porta_speed).clamp(0, 0xFFFF) as u16;
                    } else {
                        match ch.cmd {
                            GT2_CMD_PORTA_UP => {
                                let spd = calc_gt2_stbl_speed(
                                    ch.cmd_data,
                                    ch.last_note,
                                    &self.st_l,
                                    &self.st_r,
                                );
                                ch.freq = (ch.freq as i32 + spd).clamp(0, 0xFFFF) as u16;
                            }
                            GT2_CMD_PORTA_DOWN => {
                                let spd = calc_gt2_stbl_speed(
                                    ch.cmd_data,
                                    ch.last_note,
                                    &self.st_l,
                                    &self.st_r,
                                );
                                ch.freq = (ch.freq as i32 - spd).clamp(0, 0xFFFF) as u16;
                            }
                            GT2_CMD_TONE_PORTA if ch.cmd_data > 0 => {
                                step_gt2_toneporta(ch, ch.cmd_data, &self.st_l, &self.st_r);
                            }
                            GT2_CMD_VIBRATO if ch.cmd_data > 0 => {
                                let ptr = ch.cmd_data as usize;
                                step_gt2_vibrato(ch, ptr, &self.st_l, &self.st_r);
                            }
                            _ if ch.st_ptr > 0 && !(1..=4).contains(&ch.cmd) && !is_inline_arp => {
                                if ch.vibdelay > 1 {
                                    ch.vibdelay -= 1;
                                } else {
                                    let ptr = ch.st_ptr;
                                    step_gt2_vibrato(ch, ptr, &self.st_l, &self.st_r);
                                }
                            }
                            _ => {}
                        }
                    }
                }

                self.exec_ptbl(c_idx, v_idx);

                {
                    let ch = &mut self.chips[c_idx].channels[v_idx];
                    if ch.cmd == GT2_CMD_NOTE_CUT && tick_in_row >= ch.cmd_data as usize {
                        ch.gate = 0xFE;
                    }
                }

                let (ctrl, freq, pulse, ad, sr_v, mix_gain) = {
                    let ch = &self.chips[c_idx].channels[v_idx];
                    (
                        ch.wave & ch.gate,
                        ch.freq,
                        ch.pulse,
                        ch.ad,
                        ch.sr,
                        if ch.muted { 0.0 } else { 1.0 },
                    )
                };
                self.chips[c_idx]
                    .sid
                    .write_hw_voice(v_idx, ctrl, freq, pulse, ad, sr_v, mix_gain);
            }

            self.exec_ftbl(c_idx);
        }
    }

    fn render_chunk(
        &mut self,
        buf: &ProgressiveAudioBuffer,
        chunk_start: usize,
        chunk_end: usize,
        cancel: &AtomicBool,
    ) -> bool {
        if cancel.load(Ordering::Acquire) {
            return false;
        }
        let len = chunk_end.saturating_sub(chunk_start);
        if len == 0 {
            return true;
        }

        let mut chunk_pcm = vec![0.0_f32; len * 2];
        let mut chunk_voice = self.out.alloc_voice_chunk(len);
        let mut chunk_voice_mix = self.out.alloc_voice_chunk(len);
        let num_chips = self.chips.len();
        let chip_gains: [(f32, f32); 3] = [
            vice_chip_gains(0, self.stereo_mode),
            vice_chip_gains(3, self.stereo_mode),
            vice_chip_gains(6, self.stereo_mode),
        ];

        while self.cur_sample < chunk_end {
            if cancel.load(Ordering::Relaxed) {
                return false;
            }
            if self.cur_row >= self.row_schedule.len() {
                self.cur_sample = chunk_end;
                break;
            }

            let rs = self.row_schedule[self.cur_row];
            if self.cur_sample < rs.start_sample {
                self.cur_sample = rs.start_sample.min(chunk_end);
                continue;
            }

            let row_len = rs.end_sample - rs.start_sample;
            let tick_s1 = rs.start_sample + ((self.cur_tick + 1) * row_len) / rs.n_ticks;
            if !self.tick_prepared {
                self.step_gt2_tick(self.cur_row, self.cur_tick, rs.n_ticks);
                self.tick_prepared = true;
            }

            let seg_end = tick_s1.min(chunk_end);
            for global_f in self.cur_sample..seg_end {
                let local = global_f - chunk_start;
                let write_ctrl = local == 0 || (global_f & (CTRL_STRIDE - 1)) == 0;
                let ctrl_blk = global_f / CTRL_STRIDE;
                for c_idx in 0..num_chips {
                    let (s, vs, vs_filt) =
                        self.chips[c_idx].sid.render_hw_sample_with_voices_and_filtered();
                    let scaled = s * self.chip_scale;
                    let (gl, gr) = chip_gains[c_idx];
                    chunk_pcm[local * 2] += scaled * gl;
                    chunk_pcm[local * 2 + 1] += scaled * gr;

                    let mv_scale = self.chips[c_idx].master_vol as f32 / 15.0;
                    if write_ctrl {
                        if let Some(reg_slot) = buf.chip_regs.get(c_idx).and_then(|c| c.get(ctrl_blk)) {
                            let regs = self.chips[c_idx].sid.regs_snapshot();
                            for (dst, &val) in reg_slot.iter().zip(regs.iter()) {
                                dst.store(val, Ordering::Relaxed);
                            }
                        }
                    }
                    let v_base = c_idx * 3;
                    for v in 0..3 {
                        let g_v = v_base + v;
                        if g_v < MAX_SCOPE_VOICES && self.out.used_voices[g_v] {
                            chunk_voice[g_v][local] = vs[v] * mv_scale;
                            chunk_voice_mix[g_v][local] = vs_filt[v] * self.chip_scale;
                            if write_ctrl {
                                if let Some(ctrl_row) = buf.voice_ctrl.get(g_v).and_then(|c| c.get(ctrl_blk)) {
                                    ctrl_row.store(self.chips[c_idx].sid.voice_ctrl(v), Ordering::Relaxed);
                                }
                            }
                        }
                    }
                }
            }
            self.cur_sample = seg_end;

            if self.cur_sample >= tick_s1 {
                self.tick_prepared = false;
                self.cur_tick += 1;
                if self.cur_tick >= rs.n_ticks {
                    self.cur_row += 1;
                    self.cur_tick = 0;
                }
            }
        }

        self.out.finalize_chunk(
            buf,
            chunk_start,
            chunk_end,
            &chunk_pcm,
            &chunk_voice,
            &chunk_voice_mix,
            cancel,
        )
    }
}

pub(crate) fn build_tracker_row_schedule(
    row_times: &[f64],
    total_rows: usize,
    sr: u32,
    multispeed: i32,
    is_ntsc: bool,
) -> (Vec<RowSchedule>, usize) {
    let ms = multispeed.clamp(0, 16);
    let ms_scale = if ms == 0 { 0.5 } else { ms.max(1) as f64 };
    let base_fps = if is_ntsc { NTSC_FPS } else { PAL_FPS };
    let eff_fps = base_fps * ms_scale;

    let mut row_schedule = Vec::with_capacity(total_rows);
    let mut prev_s = 0usize;
    for r in 0..total_rows {
        let t0 = if row_times[r].is_finite() {
            row_times[r].max(0.0)
        } else {
            0.0
        };
        let t1 = if row_times[r + 1].is_finite() {
            row_times[r + 1].max(t0)
        } else {
            t0
        };
        let s0 = if r == 0 {
            (t0 * sr as f64).round() as usize
        } else {
            prev_s
        };
        let s1 = ((t1 * sr as f64).round() as usize).max(s0);
        let n_ticks = ((t1 - t0) * eff_fps).round().max(1.0) as usize;
        prev_s = s1;
        row_schedule.push(RowSchedule {
            start_sample: s0,
            end_sample: s1,
            n_ticks,
        });
    }
    (row_schedule, prev_s.max(1))
}

/// Safe slice-based entry point for chip-stateful GT2 tracker preview playback (`1..=3` `StatefulSidChip`s).
#[allow(clippy::too_many_arguments)]
pub fn load_sid_preview_chips_progressive_slices(
    num_sids: u32,
    chip_is_6581: &[bool],
    multispeed: i32,
    sample_rate: u32,
    muted_voice_mask: u16,
    total_rows: usize,
    row_times: &[f64],
    rows: &[NativeTrackerPreviewRow],
    insts: &[NativeTrackerPreviewInst],
    wt_l: &[u8],
    wt_r: &[u8],
    pt_l: &[u8],
    pt_r: &[u8],
    ft_l: &[u8],
    ft_r: &[u8],
    st_l: &[u8],
    st_r: &[u8],
    is_ntsc: bool,
) -> usize {
    let sr = sample_rate.max(22050);
    let n_sids = (num_sids as usize).clamp(1, 3);
    let n_ch = n_sids * 3;
    if total_rows == 0 || row_times.len() < total_rows + 1 || rows.len() < n_ch * total_rows {
        return load_pcm_buffer(Vec::new(), sr);
    }

    let my_epoch = begin_progressive_player_session();
    PLAYER.live_voice_mute_mask.store(muted_voice_mask, Ordering::Relaxed);
    let (row_schedule, total_frames) =
        build_tracker_row_schedule(row_times, total_rows, sr, multispeed, is_ntsc);
    let mut used_voices = [false; MAX_SCOPE_VOICES];
    for v in 0..n_ch.min(MAX_SCOPE_VOICES) {
        used_voices[v] = true;
    }

    let Some(prog_buf) = alloc_progressive_buffer(sr, total_frames, used_voices, true) else {
        return load_pcm_buffer(Vec::new(), sr);
    };

    let default_inst = if insts.is_empty() { 0 } else { 1 };
    let chips: Vec<ChipPlayerState> = (0..n_sids)
        .map(|c| {
            let is_6581 = chip_is_6581.get(c).copied().unwrap_or(false);
            ChipPlayerState::new(is_6581, sr, default_inst, 0, c)
        })
        .collect();

    let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);
    let chip_scale = compute_chip_scale(n_sids, stereo_mode);

    let mut state = ChipChunkRenderState {
        chips,
        total_rows,
        rows: rows[..n_ch * total_rows].to_vec(),
        insts: insts.to_vec(),
        wt_l: wt_l.to_vec(),
        wt_r: wt_r.to_vec(),
        pt_l: pt_l.to_vec(),
        pt_r: pt_r.to_vec(),
        ft_l: ft_l.to_vec(),
        ft_r: ft_r.to_vec(),
        st_l: st_l.to_vec(),
        st_r: st_r.to_vec(),
        row_schedule,
        cur_row: 0,
        cur_tick: 0,
        cur_sample: 0,
        tick_prepared: false,
        stereo_mode,
        chip_scale,
        out: ProgressiveOutputState::new(sr, total_frames, used_voices),
    };

    launch_progressive_render(sr, total_frames, my_epoch, prog_buf, move |buf, s, e, c| {
        state.render_chunk(buf, s, e, c)
    })
}

/// FFI entry point converting `NativeTrackerPreviewSong` raw pointers into safe slices and launching progressive chip playback.
///
/// # Safety
/// All non-null pointers in `song` must point to valid, aligned arrays of at least the specified lengths.
pub unsafe fn load_sid_preview_chips_progressive(song: &NativeTrackerPreviewSong) -> usize {
    let sr = song.sample_rate.max(22050);
    let n_sids = (song.num_sids as usize).clamp(1, 3);
    let n_ch = n_sids * 3;
    if song.total_rows == 0 || song.row_times.is_null() || song.rows.is_null() {
        return load_pcm_buffer(Vec::new(), sr);
    }
    let Some(total_cells) = n_ch.checked_mul(song.total_rows) else {
        return load_pcm_buffer(Vec::new(), sr);
    };
    let Some(time_len) = song.total_rows.checked_add(1) else {
        return load_pcm_buffer(Vec::new(), sr);
    };

    let mut chip_6581 = [false; 3];
    if !song.chip_is_6581.is_null() {
        let s = std::slice::from_raw_parts(song.chip_is_6581, n_sids);
        for c in 0..n_sids {
            chip_6581[c] = s[c] != 0;
        }
    }

    let row_times = std::slice::from_raw_parts(song.row_times, time_len);
    let rows = std::slice::from_raw_parts(song.rows, total_cells);
    let insts = if !song.insts.is_null() && song.num_insts > 0 {
        std::slice::from_raw_parts(song.insts, song.num_insts)
    } else {
        &[]
    };

    let table_pair = |l: *const u8, r: *const u8, len: usize| -> (&[u8], &[u8]) {
        if !l.is_null() && !r.is_null() && len > 0 {
            (
                std::slice::from_raw_parts(l, len),
                std::slice::from_raw_parts(r, len),
            )
        } else {
            (&[], &[])
        }
    };
    let (wt_l, wt_r) = table_pair(song.wt_l, song.wt_r, song.wt_len);
    let (pt_l, pt_r) = table_pair(song.pt_l, song.pt_r, song.pt_len);
    let (ft_l, ft_r) = table_pair(song.ft_l, song.ft_r, song.ft_len);
    let (st_l, st_r) = table_pair(song.st_l, song.st_r, song.st_len);

    load_sid_preview_chips_progressive_slices(
        song.num_sids,
        &chip_6581[..n_sids],
        song.multispeed,
        sr,
        song.muted_voice_mask,
        song.total_rows,
        row_times,
        rows,
        insts,
        wt_l,
        wt_r,
        pt_l,
        pt_r,
        ft_l,
        ft_r,
        st_l,
        st_r,
        song.is_ntsc != 0,
    )
}

pub fn buffered_audio_frames() -> usize {
    PLAYER
        .buffer
        .lock()
        .map(|g| g.data.buffered_frames())
        .unwrap_or(0)
}

pub fn play_audio() -> bool {
    ensure_audio_thread_started();
    let total = PLAYER
        .buffer
        .lock()
        .map(|g| g.data.total_frames())
        .unwrap_or(0);
    if total == 0 {
        return false;
    }
    if PLAYER.frame_pos.load(Ordering::Relaxed) >= total {
        PLAYER.frame_pos.store(0, Ordering::SeqCst);
    }
    PLAYER.is_playing.store(true, Ordering::SeqCst);
    true
}

pub fn pause_audio() {
    PLAYER.is_playing.store(false, Ordering::SeqCst);
}

pub fn stop_audio() {
    PLAYER.is_playing.store(false, Ordering::SeqCst);
    PLAYER.load_epoch.fetch_add(1, Ordering::SeqCst);
    cancel_and_join_render_job();
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
    PLAYER.live_voice_mute_mask.store(0, Ordering::Relaxed);
}

pub fn seek_audio(frame: usize) {
    let (total, buffered) = PLAYER
        .buffer
        .lock()
        .map(|g| (g.data.total_frames(), g.data.buffered_frames()))
        .unwrap_or((0, 0));
    let max_seek = buffered.min(total);
    PLAYER.frame_pos.store(frame.min(max_seek), Ordering::SeqCst);
}

pub fn set_audio_loop(start_frame: usize, end_frame: usize) {
    PLAYER.loop_start.store(start_frame, Ordering::SeqCst);
    PLAYER.loop_end.store(end_frame, Ordering::SeqCst);
}

pub fn set_audio_speed(speed_pct: u32) {
    PLAYER.speed_pct.store(speed_pct.clamp(25, 200), Ordering::SeqCst);
}

pub fn audio_status() -> (usize, usize, u32, bool) {
    let (total, sr) = PLAYER
        .buffer
        .lock()
        .map(|g| (g.data.total_frames(), g.data.sample_rate()))
        .unwrap_or((0, 44100));
    let pos = PLAYER.frame_pos.load(Ordering::Relaxed).min(total);
    let playing = PLAYER.is_playing.load(Ordering::Relaxed);
    (pos, total, sr, playing)
}

/// Extracts a centered oscilloscope window and log-spaced FFT spectrum bins around the current playhead
/// (or from the live keyboard synth ring buffer when auditioning).
pub fn get_scope_and_spectrum(out_scope: &mut [f32], out_bins: &mut [f32]) {
    let is_playing = PLAYER.is_playing.load(Ordering::Relaxed);
    if !is_playing {
        if let Ok(ring) = LIVE_RING.lock() {
            if ring.active {
                let mut linear = [0.0_f32; LIVE_RING_LEN];
                let wp = ring.write_pos;
                for i in 0..LIVE_RING_LEN {
                    linear[i] = ring.buf[(wp + i) & (LIVE_RING_LEN - 1)];
                }
                let sr = ring.sample_rate;
                drop(ring);
                fill_scope_and_fft_from_mono(&linear, sr, out_scope, out_bins);
                return;
            }
        }
    }
    let pos = PLAYER.frame_pos.load(Ordering::Relaxed);
    if !is_playing {
        let total = PLAYER
            .buffer
            .lock()
            .map(|g| g.data.total_frames())
            .unwrap_or(0);
        if pos == 0 || pos >= total {
            out_scope.fill(0.0);
            out_bins.fill(0.0);
            return;
        }
    }
    get_scope_and_spectrum_impl(None, out_scope, out_bins);
}

/// Extracts a rising-zero-crossing triggered oscilloscope window for a single SID voice
/// from the real rendered per-voice PCM buffer at the current playback position.
pub fn get_voice_scope(voice_idx: usize, out_scope: &mut [f32]) -> bool {
    get_voice_scope_impl(voice_idx, None, out_scope)
}

/// Extracts a rising-zero-crossing triggered oscilloscope window for a single SID voice
/// at an explicit `frame_pos` (for offline MP4/stage export).
pub fn get_voice_scope_at(voice_idx: usize, frame_pos: usize, out_scope: &mut [f32]) -> bool {
    get_voice_scope_impl(voice_idx, Some(frame_pos), out_scope)
}

fn get_voice_scope_impl(voice_idx: usize, explicit_pos: Option<usize>, out_scope: &mut [f32]) -> bool {
    out_scope.fill(0.0);
    if out_scope.is_empty() || voice_idx >= MAX_SCOPE_VOICES {
        return false;
    }
    if explicit_pos.is_none()
        && (PLAYER.live_voice_mute_mask.load(Ordering::Relaxed) & (1u16 << voice_idx)) != 0
    {
        return true;
    }

    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return false,
    };
    let total = data.total_frames();
    let avail = data.buffered_frames().min(total);
    if total == 0 || voice_idx >= data.voice_count() {
        return false;
    }
    if data.voice_is_empty(voice_idx) {
        // Per-voice capture is active, this voice simply has no notes (silent).
        return true;
    }

    let buf_len = data.voice_len(voice_idx, avail);
    let pos = match explicit_pos {
        Some(p) => p.min(buf_len),
        None => {
            let p = PLAYER.frame_pos.load(Ordering::Relaxed).min(buf_len);
            if !PLAYER.is_playing.load(Ordering::Relaxed) && (p == 0 || p >= total) {
                return true;
            }
            p
        }
    };
    if buf_len == 0 {
        return true;
    }
    // 4x stride gives a ~11.6 ms window for 128 display points @ 44.1 kHz (~0.8 cycles at 65 Hz,
    // ~5 cycles at 440 Hz), centered on the nearest rising zero-crossing to `pos` so pitch changes
    // stay visually locked to the center of the scope (matching the MP4 video generator).
    const STRIDE: usize = 4;
    let half_win = (out_scope.len() * STRIDE) / 2;
    let search_half = half_win.min(512);
    let mut center = pos;
    let max_idx = buf_len.saturating_sub(2);
    for d in 0..=search_half {
        if pos >= d {
            let f = pos - d;
            if f < max_idx
                && data.voice_sample_i16(voice_idx, f) <= 0
                && data.voice_sample_i16(voice_idx, f + 1) > 0
            {
                center = f;
                break;
            }
        }
        let f2 = pos + d;
        if d > 0
            && f2 < max_idx
            && data.voice_sample_i16(voice_idx, f2) <= 0
            && data.voice_sample_i16(voice_idx, f2 + 1) > 0
        {
            center = f2;
            break;
        }
    }
    let start = center.saturating_sub(half_win);

    for (i, dst) in out_scope.iter_mut().enumerate() {
        let f = start + i * STRIDE;
        if f < buf_len {
            *dst = data.voice_sample_f32(voice_idx, f).clamp(-1.0, 1.0);
        }
    }
    true
}

/// Returns the live SID hardware voice control register (`$D404/$D40B/$D412`) at the current
/// playback position for `voice_idx`, or `-1` when per-tick control telemetry is unavailable.
pub fn get_voice_ctrl(voice_idx: usize) -> i32 {
    get_voice_ctrl_impl(voice_idx, None)
}

/// Returns the SID hardware voice control register (`$D404/$D40B/$D412`) at an explicit `frame_pos`.
pub fn get_voice_ctrl_at(voice_idx: usize, frame_pos: usize) -> i32 {
    get_voice_ctrl_impl(voice_idx, Some(frame_pos))
}

fn get_voice_ctrl_impl(voice_idx: usize, explicit_pos: Option<usize>) -> i32 {
    if voice_idx >= MAX_SCOPE_VOICES {
        return -1;
    }
    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return -1,
    };
    let AudioData::Progressive(p) = data else {
        return -1;
    };
    let Some(ctrls) = p.voice_ctrl.get(voice_idx) else {
        return -1;
    };
    if ctrls.is_empty() || p.total_frames == 0 {
        return -1;
    }
    let avail = p.buffered_frames.load(Ordering::Acquire).min(p.total_frames);
    if avail == 0 {
        return 0;
    }
    let pos = match explicit_pos {
        Some(fp) => fp.min(avail.saturating_sub(1)),
        None => {
            let fp = PLAYER.frame_pos.load(Ordering::Relaxed).min(avail.saturating_sub(1));
            if !PLAYER.is_playing.load(Ordering::Relaxed) && (fp == 0 || fp >= p.total_frames.saturating_sub(1)) {
                return 0;
            }
            fp
        }
    };
    let blk = (pos / CTRL_STRIDE).min(ctrls.len().saturating_sub(1));
    ctrls[blk].load(Ordering::Relaxed) as i32
}

/// Returns a snapshot of the 25 SID hardware registers (`$D400`–`$D418`) for `chip_idx` at the current playhead.
pub fn get_chip_regs(chip_idx: usize) -> Option<[u8; 25]> {
    get_chip_regs_impl(chip_idx, None)
}

/// Returns a snapshot of the 25 SID hardware registers (`$D400`–`$D418`) for `chip_idx` at an explicit `frame_pos`.
pub fn get_chip_regs_at(chip_idx: usize, frame_pos: usize) -> Option<[u8; 25]> {
    get_chip_regs_impl(chip_idx, Some(frame_pos))
}

fn get_chip_regs_impl(chip_idx: usize, explicit_pos: Option<usize>) -> Option<[u8; 25]> {
    if chip_idx >= MAX_SID_CHIPS {
        return None;
    }
    let data = PLAYER.buffer.lock().ok()?.data.clone();
    let AudioData::Progressive(p) = data else {
        return None;
    };
    let regs_vec = p.chip_regs.get(chip_idx)?;
    if regs_vec.is_empty() || p.total_frames == 0 {
        return None;
    }
    let avail = p.buffered_frames.load(Ordering::Acquire).min(p.total_frames);
    if avail == 0 {
        return None;
    }
    let pos = match explicit_pos {
        Some(fp) => fp.min(avail.saturating_sub(1)),
        None => PLAYER.frame_pos.load(Ordering::Relaxed).min(avail.saturating_sub(1)),
    };
    let blk = (pos / CTRL_STRIDE).min(regs_vec.len().saturating_sub(1));
    let slot = &regs_vec[blk];
    Some(std::array::from_fn(|i| slot[i].load(Ordering::Relaxed)))
}

/// Extracts a zero-crossing-aligned post-filter mono scope window for a SID chip (voices chip*3..chip*3+3).
pub fn get_chip_scope(chip_idx: usize, out_scope: &mut [f32]) -> bool {
    get_chip_scope_impl(chip_idx, None, out_scope)
}

/// Extracts a zero-crossing-aligned post-filter mono scope window for a SID chip at an explicit `frame_pos`.
pub fn get_chip_scope_at(chip_idx: usize, frame_pos: usize, out_scope: &mut [f32]) -> bool {
    get_chip_scope_impl(chip_idx, Some(frame_pos), out_scope)
}

fn get_chip_scope_impl(chip_idx: usize, explicit_pos: Option<usize>, out_scope: &mut [f32]) -> bool {
    out_scope.fill(0.0);
    if out_scope.is_empty() || chip_idx >= MAX_SCOPE_VOICES / 3 {
        return false;
    }

    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return false,
    };
    let total = data.total_frames();
    let avail = data.buffered_frames().min(total);
    let base_v = chip_idx * 3;
    if total == 0 || base_v >= data.voice_count() {
        return false;
    }
    let mute_mask = if explicit_pos.is_none() {
        PLAYER.live_voice_mute_mask.load(Ordering::Relaxed)
    } else {
        0
    };
    let mut active_voices = [0usize; 3];
    let mut active_lens = [0usize; 3];
    let mut active_cnt = 0usize;
    let mut max_len = 0usize;
    for k in 0..3 {
        let v_idx = base_v + k;
        if (mute_mask & (1u16 << v_idx)) != 0 {
            continue;
        }
        if v_idx < data.voice_count() && !data.voice_is_empty(v_idx) {
            let v_len = data.voice_len(v_idx, avail);
            active_voices[active_cnt] = v_idx;
            active_lens[active_cnt] = v_len;
            max_len = max_len.max(v_len);
            active_cnt += 1;
        }
    }
    if active_cnt == 0 || max_len == 0 {
        return true;
    }

    let pos = match explicit_pos {
        Some(p) => p.min(max_len),
        None => {
            let p = PLAYER.frame_pos.load(Ordering::Relaxed).min(max_len);
            if !PLAYER.is_playing.load(Ordering::Relaxed) && (p == 0 || p >= total) {
                return true;
            }
            p
        }
    };

    const STRIDE: usize = 4;
    let chip_gain = 1.0 / (active_cnt as f32).sqrt();
    let sample_chip = |f: usize| -> f32 {
        let mut sum = 0.0_f32;
        for idx in 0..active_cnt {
            if f < active_lens[idx] {
                sum += data.voice_sample_f32(active_voices[idx], f);
            }
        }
        sum * chip_gain
    };

    let half_win = (out_scope.len() * STRIDE) / 2;
    let search_half = half_win.min(512);
    let mut center = pos;
    let max_idx = max_len.saturating_sub(2);
    for d in 0..=search_half {
        if pos >= d {
            let f = pos - d;
            if f < max_idx && sample_chip(f) <= 0.0 && sample_chip(f + 1) > 0.0 {
                center = f;
                break;
            }
        }
        let f2 = pos + d;
        if d > 0 && f2 < max_idx && sample_chip(f2) <= 0.0 && sample_chip(f2 + 1) > 0.0 {
            center = f2;
            break;
        }
    }
    let start = center.saturating_sub(half_win);
    for (i, dst) in out_scope.iter_mut().enumerate() {
        let f = start + i * STRIDE;
        if f < max_len {
            *dst = sample_chip(f).clamp(-1.0, 1.0);
        }
    }
    true
}

fn fill_scope_and_fft_from_mono(mono: &[f32], sr: u32, out_scope: &mut [f32], out_bins: &mut [f32]) {
    out_scope.fill(0.0);
    out_bins.fill(0.0);
    if mono.is_empty() {
        return;
    }
    let scope_len = out_scope.len();
    if scope_len > 0 {
        const STRIDE: usize = 4;
        let win = scope_len * STRIDE;
        let half_win = win / 2;
        let anchor = mono.len().saturating_sub(half_win + 1);
        let search_half = half_win.min(512);
        let mut center = anchor;
        let max_idx = mono.len().saturating_sub(2);
        for d in 0..=search_half {
            if anchor >= d {
                let f = anchor - d;
                if f < max_idx && mono[f] <= 0.0 && mono[f + 1] > 0.0 {
                    center = f;
                    break;
                }
            }
            let f2 = anchor + d;
            if d > 0 && f2 < max_idx && mono[f2] <= 0.0 && mono[f2 + 1] > 0.0 {
                center = f2;
                break;
            }
        }
        let start = center.saturating_sub(half_win);
        for (i, dst) in out_scope.iter_mut().enumerate() {
            if let Some(&v) = mono.get(start + i * STRIDE) {
                *dst = v.clamp(-1.0, 1.0);
            }
        }
    }
    let num_bins = out_bins.len();
    if num_bins > 0 {
        const FFT_N: usize = 2048;
        let mut input = vec![0.0_f32; FFT_N];
        let start = mono.len().saturating_sub(FFT_N);
        let avail = mono.len().min(FFT_N);
        let pad = FFT_N - avail;
        for i in 0..avail {
            let v = mono[start + i];
            let win = 0.5 * (1.0 - (TAU * (pad + i) as f32 / (FFT_N - 1) as f32).cos());
            input[pad + i] = v * win;
        }
        compute_log_spectrum_bins(&mut input, sr, out_bins);
    }
}

fn compute_log_spectrum_bins(input: &mut [f32], sr: u32, out_bins: &mut [f32]) {
    let fft_n = input.len();
    let num_bins = out_bins.len();
    if fft_n < 16 || num_bins == 0 {
        return;
    }
    let mut planner = RealFftPlanner::<f32>::new();
    let r2c = planner.plan_fft_forward(fft_n);
    let mut spectrum = r2c.make_output_vec();
    if r2c.process(input, &mut spectrum).is_err() {
        return;
    }
    let nyq = (sr as f32 * 0.5).max(1000.0);
    let f_min = 55.0_f32;
    let f_max = 10000.0_f32.min(nyq);
    let bin_hz = sr as f32 / fft_n as f32;
    // Compensate Hann window coherent gain (~0.5) so full-scale sine yields ~1.0 magnitude
    let norm_div = fft_n as f32 * 0.125;
    let max_k = spectrum.len().saturating_sub(1);

    for (b, dst) in out_bins.iter_mut().enumerate() {
        let t0 = b as f32 / num_bins as f32;
        let t1 = (b + 1) as f32 / num_bins as f32;
        let hz0 = f_min * (f_max / f_min).powf(t0);
        let hz1 = f_min * (f_max / f_min).powf(t1);
        let fk0 = (hz0 / bin_hz).clamp(1.0, max_k as f32);
        let fk1 = (hz1 / bin_hz).clamp(fk0, max_k as f32);

        let mag = if fk1 - fk0 < 1.0 {
            // Sub-bin linear interpolation for narrow low-frequency log bands
            let f_mid = ((hz0 * hz1).sqrt() / bin_hz).clamp(1.0, max_k as f32);
            let k_lo = (f_mid.floor() as usize).min(max_k);
            let k_hi = (k_lo + 1).min(max_k);
            let frac = f_mid - k_lo as f32;
            let m0 = spectrum[k_lo].norm() / norm_div;
            let m1 = spectrum[k_hi].norm() / norm_div;
            m0 * (1.0 - frac) + m1 * frac
        } else {
            let k0 = (fk0.floor() as usize).clamp(1, max_k);
            let k1 = (fk1.ceil() as usize).clamp(k0 + 1, spectrum.len());
            let mut peak = 0.0_f32;
            for k in k0..k1 {
                let m = spectrum[k].norm() / norm_div;
                if m > peak {
                    peak = m;
                }
            }
            peak
        };
        let db = 20.0 * (mag + 1e-6).log10();
        *dst = ((db + 50.0) / 46.0).clamp(0.0, 1.0);
    }
}

/// Extracts a centered oscilloscope window and log-spaced FFT spectrum bins at a specific frame position.
pub fn get_scope_and_spectrum_at(frame_pos: usize, out_scope: &mut [f32], out_bins: &mut [f32]) {
    get_scope_and_spectrum_impl(Some(frame_pos), out_scope, out_bins);
}

fn get_scope_and_spectrum_impl(
    explicit_pos: Option<usize>,
    out_scope: &mut [f32],
    out_bins: &mut [f32],
) {
    out_scope.fill(0.0);
    out_bins.fill(0.0);

    let data = match PLAYER.buffer.lock() {
        Ok(g) => g.data.clone(),
        Err(_) => return,
    };
    let total = data.total_frames();
    let avail = data.buffered_frames().min(total);
    let sr = data.sample_rate();
    if avail == 0 || data.is_empty() {
        return;
    }

    let pos = match explicit_pos {
        Some(p) => p.min(avail),
        None => PLAYER.frame_pos.load(Ordering::Relaxed).min(avail),
    };
    let (mute_mask, stereo_mode) = if explicit_pos.is_none() {
        (
            PLAYER.live_voice_mute_mask.load(Ordering::Relaxed),
            VICE_STEREO_MODE.load(Ordering::Relaxed),
        )
    } else {
        (0, 0)
    };

    let scope_len = out_scope.len();
    if scope_len > 0 {
        const STRIDE: usize = 4;
        let half_win = (scope_len * STRIDE) / 2;
        let search_half = half_win.min(512);
        let sample_mono = |f: usize| -> f32 {
            let (l, r) = data.sample_lr_with_mute(f, mute_mask, stereo_mode);
            0.5 * (l + r)
        };
        let mut center = pos;
        let max_idx = avail.saturating_sub(2);
        for d in 0..=search_half {
            if pos >= d {
                let f = pos - d;
                if f < max_idx && sample_mono(f) <= 0.0 && sample_mono(f + 1) > 0.0 {
                    center = f;
                    break;
                }
            }
            let f2 = pos + d;
            if d > 0 && f2 < max_idx && sample_mono(f2) <= 0.0 && sample_mono(f2 + 1) > 0.0 {
                center = f2;
                break;
            }
        }
        let start = center.saturating_sub(half_win);
        for (i, dst) in out_scope.iter_mut().enumerate() {
            let f = start + i * STRIDE;
            if f < avail {
                *dst = sample_mono(f).clamp(-1.0, 1.0);
            }
        }
    }

    let num_bins = out_bins.len();
    if num_bins > 0 {
        const FFT_N: usize = 2048;
        let start = pos.saturating_sub(FFT_N / 2);
        let mut input = vec![0.0_f32; FFT_N];
        for (i, dst) in input.iter_mut().enumerate() {
            let f = start + i;
            if f < avail {
                let (l, r) = data.sample_lr_with_mute(f, mute_mask, stereo_mode);
                let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
                *dst = 0.5 * (l + r) * win;
            }
        }
        compute_log_spectrum_bins(&mut input, sr, out_bins);
    }
}

/// Exports the currently loaded stereo PCM buffer as a 16-bit PCM WAV file.
pub fn export_current_wav(path: &str) -> Result<(), String> {
    let data = PLAYER
        .buffer
        .lock()
        .map(|g| g.data.clone())
        .map_err(|_| "Audio buffer mutex poisoned".to_string())?;
    let total_frames = data.total_frames();
    let sr = data.sample_rate();
    if total_frames == 0 || data.is_empty() {
        return Err("No audio buffer loaded to export.".to_string());
    }
    while !data.is_render_done() {
        std::thread::sleep(std::time::Duration::from_millis(5));
    }
    let export_frames = data.buffered_frames().min(total_frames);
    if export_frames == 0 {
        return Err("No audio frames rendered to export.".to_string());
    }

    let data_bytes = (export_frames * 2 * 2) as u32;
    let riff_size = 36u32.saturating_add(data_bytes);
    let byte_rate = sr * 2 * 2;

    let mut file = File::create(path).map_err(|e| format!("Failed to create WAV '{}': {}", path, e))?;
    file.write_all(b"RIFF").map_err(|e| e.to_string())?;
    file.write_all(&riff_size.to_le_bytes()).map_err(|e| e.to_string())?;
    file.write_all(b"WAVEfmt ").map_err(|e| e.to_string())?;
    file.write_all(&16u32.to_le_bytes()).map_err(|e| e.to_string())?;
    file.write_all(&1u16.to_le_bytes()).map_err(|e| e.to_string())?; // PCM
    file.write_all(&2u16.to_le_bytes()).map_err(|e| e.to_string())?; // Stereo
    file.write_all(&sr.to_le_bytes()).map_err(|e| e.to_string())?;
    file.write_all(&byte_rate.to_le_bytes()).map_err(|e| e.to_string())?;
    file.write_all(&4u16.to_le_bytes()).map_err(|e| e.to_string())?; // Block align
    file.write_all(&16u16.to_le_bytes()).map_err(|e| e.to_string())?; // Bits per sample
    file.write_all(b"data").map_err(|e| e.to_string())?;
    file.write_all(&data_bytes.to_le_bytes()).map_err(|e| e.to_string())?;

    let mute_mask = PLAYER.live_voice_mute_mask.load(Ordering::Relaxed);
    let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);
    let mut raw = Vec::with_capacity(export_frames * 4);
    for f in 0..export_frames {
        let (l, r) = data.sample_lr_with_mute(f, mute_mask, stereo_mode);
        let ql = (l.clamp(-1.0, 1.0) * 32767.0).round() as i16;
        let qr = (r.clamp(-1.0, 1.0) * 32767.0).round() as i16;
        raw.extend_from_slice(&ql.to_le_bytes());
        raw.extend_from_slice(&qr.to_le_bytes());
    }
    file.write_all(&raw).map_err(|e| e.to_string())?;
    Ok(())
}

#[cfg(test)]
pub(crate) static AUDIO_TEST_LOCK: Lazy<Mutex<()>> = Lazy::new(|| Mutex::new(()));

#[cfg(test)]
mod tests {
    use super::*;

    fn note(start: f32, dur: f32, ch: i32, pitch: i32) -> MidiPreviewNote {
        MidiPreviewNote { start_sec: start, dur_sec: dur, channel: ch, pitch, vel: 100, prog: 5 }
    }

    #[test]
    fn midi_preview_schedule_orders_note_off_then_controls_then_note_on_at_same_sample() {
        let notes = [note(0.0, 1.0, 3, 60), note(1.0, 1.0, 3, 62)];
        let ctrls = [
            MidiPreviewCtrl { time_sec: 1.0, channel: 3, kind: MIDI_CTRL_KIND_CC, number: 7, value: 40 },
            MidiPreviewCtrl { time_sec: 1.0, channel: 3, kind: MIDI_CTRL_KIND_PITCH_BEND, number: 0, value: 12000 },
        ];
        let ev = schedule_midi_events(&notes, &ctrls, 1000, 5000);
        let at_1s: Vec<MidiEvKind> = ev.iter().filter(|e| e.sample_idx == 1000).map(|e| e.kind).collect();
        assert_eq!(
            at_1s,
            vec![MidiEvKind::NoteOff, MidiEvKind::Control, MidiEvKind::PitchBend, MidiEvKind::NoteOn]
        );
        assert!(ev.windows(2).all(|w| w[0].sample_idx <= w[1].sample_idx));
    }

    #[test]
    fn midi_preview_schedule_clamps_controller_values_and_drops_unknown_kinds() {
        let notes = [note(0.0, 0.5, 0, 60)];
        let ctrls = [
            MidiPreviewCtrl { time_sec: 0.0, channel: 99, kind: MIDI_CTRL_KIND_CC, number: 500, value: -3 },
            MidiPreviewCtrl { time_sec: 0.1, channel: 0, kind: MIDI_CTRL_KIND_PITCH_BEND, number: 0, value: 99_999 },
            MidiPreviewCtrl { time_sec: 0.2, channel: 0, kind: 42, number: 1, value: 1 },
            MidiPreviewCtrl { time_sec: f32::NAN, channel: 0, kind: MIDI_CTRL_KIND_CC, number: 1, value: 64 },
        ];
        let ev = schedule_midi_events(&notes, &ctrls, 1000, 5000);
        let cc: Vec<_> = ev.iter().filter(|e| e.kind == MidiEvKind::Control).collect();
        assert_eq!(cc.len(), 2, "unknown controller kinds are dropped, NaN time is clamped to 0");
        assert_eq!((cc[0].channel, cc[0].pitch, cc[0].vel), (15, 127, 0));
        let pb = ev.iter().find(|e| e.kind == MidiEvKind::PitchBend).unwrap();
        assert_eq!(pb.vel, 16383);
        assert_eq!(ev.iter().filter(|e| e.kind == MidiEvKind::PitchBend).count(), 1);
    }

    #[test]
    fn midi_preview_without_soundfont_ignores_controllers_but_still_renders() {
        let notes = [note(0.0, 0.25, 0, 60)];
        let ctrls = [MidiPreviewCtrl { time_sec: 0.0, channel: 0, kind: MIDI_CTRL_KIND_CC, number: 7, value: 10 }];
        let pcm = render_midi_preview_pcm(None, &notes, &ctrls, 44100);
        assert!(pcm.iter().any(|&v| v.abs() > 0.01));
    }


    use super::AUDIO_TEST_LOCK;

    fn make_test_sid_note(start_sec: f32, dur_sec: f32, pitch: i32) -> SidPreviewNote {
        SidPreviewNote {
            start_sec,
            dur_sec,
            pitch,
            dyn_val: 0.85,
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
        }
    }

    #[test]
    fn progressive_load_renders_initial_chunk_and_completes_in_background() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);

        let sr = 22050_u32;
        // 6 seconds of notes (spanning 3 chunks of 2s each)
        let notes: Vec<SidPreviewNote> = (0..12)
            .map(|i| make_test_sid_note(i as f32 * 0.5, 0.4, 48 + (i % 12)))
            .collect();
        let voices: Vec<u8> = (0..notes.len()).map(|i| (i % 3) as u8).collect();

        let total_frames = unsafe {
            crate::chipforge_audio_load_sid_preview_voices_progressive(
                notes.as_ptr(),
                voices.as_ptr(),
                notes.len(),
                sr,
                0,
                1,
            )
        };
        assert!(total_frames > (sr as usize) * 5, "expected >5s song, got {total_frames}");

        let initial_buffered = crate::chipforge_audio_buffered_frames();
        assert_eq!(
            initial_buffered,
            (sr as usize) * PROGRESSIVE_CHUNK_SECONDS,
            "initial buffered_frames should be 2s"
        );
        assert!(initial_buffered < total_frames);

        // Seek past initial buffered_frames should clamp to buffered_frames while rendering
        let cur_buf = crate::chipforge_audio_buffered_frames();
        if cur_buf < total_frames {
            crate::chipforge_audio_seek(total_frames);
            let (pos, status_total, status_sr, _) = audio_status();
            assert_eq!(status_total, total_frames);
            assert_eq!(status_sr, sr);
            assert!(pos <= crate::chipforge_audio_buffered_frames());
        }

        // Wait for background thread to complete all chunks (generous timeout under full-suite debug contention)
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(60);
        while crate::chipforge_audio_buffered_frames() < total_frames {
            assert!(
                std::time::Instant::now() < deadline,
                "progressive background render timed out at {}/{}",
                crate::chipforge_audio_buffered_frames(),
                total_frames
            );
            std::thread::sleep(std::time::Duration::from_millis(20));
        }

        assert_eq!(crate::chipforge_audio_buffered_frames(), total_frames);

        // Seeking across full song should now work up to total_frames
        crate::chipforge_audio_seek(total_frames - 100);
        let (pos, _, _, _) = audio_status();
        assert_eq!(pos, total_frames - 100);

        // Verify audio samples & per-voice scopes are populated across early and late chunks
        let data = PLAYER.buffer.lock().unwrap().data.clone();
        assert!(data.is_render_done());
        let mut has_early = false;
        for f in 0..(sr as usize) {
            let (l, r) = data.sample_lr(f);
            assert!(l.is_finite() && r.is_finite());
            if l.abs() > 0.01 || r.abs() > 0.01 {
                has_early = true;
            }
        }
        assert!(has_early, "first chunk should contain audible samples");

        let mut has_late = false;
        for f in (sr as usize * 4)..total_frames {
            let (l, r) = data.sample_lr(f);
            assert!(l.is_finite() && r.is_finite());
            if l.abs() > 0.01 || r.abs() > 0.01 {
                has_late = true;
            }
        }
        assert!(has_late, "late chunk should contain audible samples");

        // Verify scope helpers work on progressive buffer (seek 120ms into note 6 on voice 0)
        let _ = play_audio();
        crate::chipforge_audio_seek(sr as usize * 3 + (sr as usize / 8));
        let mut scope = [0.0_f32; 128];
        let mut bins = [0.0_f32; 16];
        get_scope_and_spectrum(&mut scope, &mut bins);
        assert!(scope.iter().any(|&v| v.abs() > 0.005));
        assert!(get_voice_scope(0, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005));
        assert!(get_chip_scope(0, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005));

        crate::chipforge_audio_stop();
    }

    #[test]
    fn stop_and_reload_cancel_background_render_cleanly() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);

        let sr = 22050_u32;
        let long_notes: Vec<SidPreviewNote> = (0..40)
            .map(|i| make_test_sid_note(i as f32 * 0.5, 0.45, 48 + (i % 12)))
            .collect();
        let voices: Vec<u8> = vec![0; long_notes.len()];

        let total1 = unsafe {
            crate::chipforge_audio_load_sid_preview_voices_progressive(
                long_notes.as_ptr(),
                voices.as_ptr(),
                long_notes.len(),
                sr,
                0,
                1,
            )
        };
        assert!(total1 > (sr as usize) * 10);

        // Stop immediately cancels & joins background render thread
        crate::chipforge_audio_stop();
        assert!(PLAYER.render_job.lock().unwrap().is_none());
        let data_after_stop = PLAYER.buffer.lock().unwrap().data.clone();
        assert!(data_after_stop.is_render_done());

        // Reloading immediately cancels previous background job cleanly
        let total2 = unsafe {
            crate::chipforge_audio_load_sid_preview_voices_progressive(
                long_notes.as_ptr(),
                voices.as_ptr(),
                long_notes.len(),
                sr,
                0,
                1,
            )
        };
        assert_eq!(total2, total1);
        // Static non-progressive load cancels background job and reports buffered_frames == total_frames
        let static_pcm = vec![0.1_f32; 2000 * 2];
        let static_total = load_pcm_buffer(static_pcm, sr);
        assert_eq!(static_total, 2000);
        assert_eq!(crate::chipforge_audio_buffered_frames(), 2000);
        assert!(PLAYER.render_job.lock().unwrap().is_none());

        crate::chipforge_audio_stop();
    }

    #[test]
    fn callback_buffers_silently_without_advancing_past_buffered_frames() {
        let total_frames = 100usize;
        let mut samples = Vec::with_capacity(total_frames * 2);
        samples.resize_with(total_frames * 2, || AtomicU32::new(0));
        for f in 0..10 {
            samples[f * 2].store(0.5_f32.to_bits(), Ordering::Relaxed);
            samples[f * 2 + 1].store((-0.5_f32).to_bits(), Ordering::Relaxed);
        }
        let prog = Arc::new(ProgressiveAudioBuffer {
            samples,
            voice_mono: Vec::new(),
            voice_mix_mono: Vec::new(),
            voice_ctrl: Vec::new(),
            chip_regs: Vec::new(),
            buffered_frames: AtomicUsize::new(10),
            render_done: AtomicBool::new(false),
            total_frames,
            sample_rate: 44100,
        });
        let data = AudioData::Progressive(Arc::clone(&prog));

        let mut cursor = SongCursorState::new();
        // Step through the 10 buffered frames
        for _ in 0..10 {
            let (l, r, end) = cursor.step_frame(
                &data,
                total_frames,
                10,
                false,
                false,
                0,
                0,
                1.0,
                64,
                0.25,
                0.25,
                0,
                0,
            );
            assert!(!end);
            assert!(l > 0.0 && r < 0.0);
        }
        assert_eq!(cursor.frac_cursor as usize, 10);

        // Step while still buffering at avail=10: must NOT advance past 10, must NOT signal end, and must decay to silence
        let mut last_amp = 1.0_f32;
        for _ in 0..10 {
            let (l, r, end) = cursor.step_frame(
                &data,
                total_frames,
                10,
                false,
                false,
                0,
                0,
                1.0,
                64,
                0.25,
                0.25,
                0,
                0,
            );
            assert!(!end, "buffering must not stop playback");
            assert_eq!(cursor.frac_cursor as usize, 10, "cursor must not advance past buffered_frames");
            last_amp = l.abs().max(r.abs());
        }
        assert_eq!(last_amp, 0.0, "buffering must decay smoothly to silence");

        // Now chunk 2 arrives (buffered_frames advances to 20, render_done = true at end)
        for f in 10..20 {
            prog.samples[f * 2].store(0.4_f32.to_bits(), Ordering::Relaxed);
            prog.samples[f * 2 + 1].store(0.4_f32.to_bits(), Ordering::Relaxed);
        }
        prog.buffered_frames.store(20, Ordering::Release);

        let (l, r, end) = cursor.step_frame(
            &data,
            total_frames,
            20,
            false,
            false,
            0,
            0,
            1.0,
            64,
            0.25,
            0.25,
            0,
            0,
        );
        assert!(!end);
        assert!(l > 0.0 && r > 0.0, "playback must resume when buffered_frames advances");
        assert_eq!(cursor.frac_cursor as usize, 11);

        // Once render_done = true and cursor reaches avail=total, reached_end triggers after ramp_down
        prog.buffered_frames.store(100, Ordering::Release);
        prog.render_done.store(true, Ordering::Release);
        cursor.frac_cursor = 100.0;
        let mut ended = false;
        for _ in 0..10 {
            let (_, _, end) = cursor.step_frame(
                &data,
                total_frames,
                100,
                true,
                false,
                0,
                0,
                1.0,
                64,
                0.25,
                0.25,
                0,
                0,
            );
            if end {
                ended = true;
                break;
            }
        }
        assert!(ended, "reaching end of finished buffer must signal end");
    }

    fn wait_for_progressive_done(total_frames: usize) {
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(30);
        while crate::chipforge_audio_buffered_frames() < total_frames {
            assert!(
                std::time::Instant::now() < deadline,
                "progressive render timed out at {}/{}",
                crate::chipforge_audio_buffered_frames(),
                total_frames
            );
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
    }

    fn measure_active_rms_and_hf(sr: u32, start_f: usize, end_f: usize, hf_cutoff_hz: f32) -> (f32, f32) {
        let data = PLAYER.buffer.lock().unwrap().data.clone();
        assert!(data.is_render_done());
        let mut sum_sq = 0.0_f64;
        let n = (end_f - start_f).max(1);
        for f in start_f..end_f {
            let (l, r) = data.sample_lr(f);
            assert!(l.is_finite() && r.is_finite());
            let m = 0.5 * (l + r) as f64;
            sum_sq += m * m;
        }
        let rms = (sum_sq / n as f64).sqrt() as f32;

        const FFT_N: usize = 2048;
        let fft_start = start_f;
        let mut input = vec![0.0_f32; FFT_N];
        for (i, dst) in input.iter_mut().enumerate() {
            let (l, r) = data.sample_lr(fft_start + i);
            let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
            *dst = 0.5 * (l + r) * win;
        }
        let mut planner = RealFftPlanner::<f32>::new();
        let r2c = planner.plan_fft_forward(FFT_N);
        let mut spec = r2c.make_output_vec();
        r2c.process(&mut input, &mut spec).unwrap();
        let bin_hz = sr as f32 / FFT_N as f32;
        let min_k = ((hf_cutoff_hz / bin_hz).ceil() as usize).max(1);
        let mut hf_energy = 0.0_f32;
        for c in spec.iter().skip(min_k) {
            hf_energy += c.norm_sqr();
        }
        (rms, hf_energy)
    }

    #[test]
    fn test_chip_stateful_tracker_preview_vol_and_filter() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);

        assert_eq!(std::mem::size_of::<NativeTrackerPreviewRow>(), 4);
        assert_eq!(std::mem::align_of::<NativeTrackerPreviewRow>(), 1);
        assert_eq!(std::mem::size_of::<NativeTrackerPreviewInst>(), 16);
        assert_eq!(std::mem::align_of::<NativeTrackerPreviewInst>(), 2);
        assert_eq!(std::mem::size_of::<NativeTrackerPreviewSong>(), 160);
        assert_eq!(std::mem::align_of::<NativeTrackerPreviewSong>(), 8);

        let sr = 22050_u32;
        let total_rows = 12_usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF4,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let wt_l = [0x21_u8, 0xFF]; // Sawtooth + Gate, then Stop
        let wt_r = [0x00_u8, 0x00];
        let ft_l = [0x90_u8, 0x00, 0xFF]; // LP mode, set cutoff, stop
        let ft_r = [0x01_u8, 0x0C, 0x00]; // res=0, voice0 mask=1, cutoff=0x0C (~548 Hz on 8580)
        let chip_is_6581 = [0_u8];

        let run_case = |vol_cmd_data: u8, ft_ptr_cmd: Option<u8>| -> (f32, f32) {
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
                note: 0x60 + 48, // C-4
                inst: 1,
                cmd: 0x0D,
                data: vol_cmd_data,
            };
            if let Some(fp) = ft_ptr_cmd {
                rows[1] = NativeTrackerPreviewRow {
                    note: 0xBD,
                    inst: 0,
                    cmd: 0x0A,
                    data: fp,
                };
            }
            let song = NativeTrackerPreviewSong {
                num_sids: 1,
                multispeed: 1,
                sample_rate: sr,
                muted_voice_mask: 0,
                is_ntsc: 0,
                _pad0: 0,
                chip_is_6581: chip_is_6581.as_ptr(),
                total_rows,
                row_times: row_times.as_ptr(),
                rows: rows.as_ptr(),
                insts: insts.as_ptr(),
                num_insts: insts.len(),
                wt_l: wt_l.as_ptr(),
                wt_r: wt_r.as_ptr(),
                wt_len: wt_l.len(),
                pt_l: std::ptr::null(),
                pt_r: std::ptr::null(),
                pt_len: 0,
                ft_l: ft_l.as_ptr(),
                ft_r: ft_r.as_ptr(),
                ft_len: ft_l.len(),
                st_l: std::ptr::null(),
                st_r: std::ptr::null(),
                st_len: 0,
            };
            let frames = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
            assert!(frames > 25000);
            wait_for_progressive_done(frames);
            measure_active_rms_and_hf(sr, 4000, 24000, 1500.0)
        };

        let (rms_vol15, hf_bypass) = run_case(15, None);
        let (rms_vol4, _) = run_case(4, None);
        let (rms_filt, hf_filt) = run_case(15, Some(1));

        assert!(
            rms_vol15 > 0.05 && rms_vol4 > 0.005,
            "expected audible signal (vol15={rms_vol15}, vol4={rms_vol4})"
        );
        assert!(
            rms_vol4 < rms_vol15 * 0.45,
            "0x0D $D418 vol=4 (rms={rms_vol4}) should be clearly quieter than vol=15 (rms={rms_vol15})"
        );
        assert!(
            rms_filt > 0.01 && hf_bypass > 1.0,
            "expected audible filtered signal and strong bypass HF (rms_filt={rms_filt}, hf_bypass={hf_bypass})"
        );
        assert!(
            hf_filt < hf_bypass * 0.15,
            "0x0A LP filter at cutoff 0x0C should strongly attenuate >1.5kHz energy (hf_filt={hf_filt}, hf_bypass={hf_bypass})"
        );

        crate::chipforge_audio_stop();
    }

    #[test]
    fn test_chip_stateful_tracker_preview_progressive_chunks_and_commands() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);

        let sr = 22050_u32;
        let total_rows = 40_usize; // 4.8s -> spans 3 chunks
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xC6,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 2,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 1,
            ft_ptr: 0,
            st_ptr: 1,
        }];
        let wt_l = [0x41_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];
        let pt_l = [0x84_u8, 0x08, 0x08, 0xFF];
        let pt_r = [0x00_u8, 0x10, 0xF0, 0x02];
        let st_l = [0x82_u8]; // calculated vibrato / porta
        let st_r = [0x04_u8];
        let chip_is_6581 = [0_u8, 1_u8]; // mixed 8580 + 6581

        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            6 * total_rows
        ];
        // SID 1 ch 0: note + 0x05 AD + 0x01 porta up + 0xBE keyoff
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0x05, data: 0x18 };
        rows[4] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x01, data: 1 };
        rows[12] = NativeTrackerPreviewRow { note: 0xBE, inst: 0, cmd: 0, data: 0 };
        rows[20] = NativeTrackerPreviewRow { note: 0x60 + 52, inst: 1, cmd: 0x06, data: 0xD4 };
        // SID 2 ch 3: note at 2.4s (second chunk) + 0x02 porta down
        rows[3 * total_rows + 20] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 1, cmd: 0, data: 0 };
        rows[3 * total_rows + 24] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x02, data: 1 };

        let song = NativeTrackerPreviewSong {
            num_sids: 2,
            multispeed: 1,
            sample_rate: sr,
            muted_voice_mask: 0,
            is_ntsc: 0,
            _pad0: 0,
            chip_is_6581: chip_is_6581.as_ptr(),
            total_rows,
            row_times: row_times.as_ptr(),
            rows: rows.as_ptr(),
            insts: insts.as_ptr(),
            num_insts: insts.len(),
            wt_l: wt_l.as_ptr(),
            wt_r: wt_r.as_ptr(),
            wt_len: wt_l.len(),
            pt_l: pt_l.as_ptr(),
            pt_r: pt_r.as_ptr(),
            pt_len: pt_l.len(),
            ft_l: std::ptr::null(),
            ft_r: std::ptr::null(),
            ft_len: 0,
            st_l: st_l.as_ptr(),
            st_r: st_r.as_ptr(),
            st_len: st_l.len(),
        };

        let total_frames = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert!(total_frames > (sr as usize) * 4);
        assert_eq!(crate::chipforge_audio_buffered_frames(), (sr as usize) * PROGRESSIVE_CHUNK_SECONDS);
        wait_for_progressive_done(total_frames);

        let _ = play_audio();
        crate::chipforge_audio_seek((sr as usize) * 3); // inside SID 2 note
        let mut scope = [0.0_f32; 128];
        assert!(get_voice_scope(3, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005), "SID 2 voice 3 scope should have signal");
        assert!(get_chip_scope(1, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005), "SID 2 chip scope should have signal");

        crate::chipforge_audio_stop();
    }

    fn make_unit_chunk_state(
        rows: Vec<NativeTrackerPreviewRow>,
        insts: Vec<NativeTrackerPreviewInst>,
        wt_l: Vec<u8>,
        wt_r: Vec<u8>,
        st_l: Vec<u8>,
        st_r: Vec<u8>,
    ) -> ChipChunkRenderState {
        let total_rows = rows.len() / 3;
        let row_schedule = (0..total_rows)
            .map(|r| RowSchedule {
                start_sample: r * 1000,
                end_sample: (r + 1) * 1000,
                n_ticks: 6,
            })
            .collect();
        ChipChunkRenderState {
            chips: vec![ChipPlayerState::new(false, 22050, 1, 0, 0)],
            total_rows,
            rows,
            insts,
            wt_l,
            wt_r,
            pt_l: Vec::new(),
            pt_r: Vec::new(),
            ft_l: Vec::new(),
            ft_r: Vec::new(),
            st_l,
            st_r,
            row_schedule,
            cur_row: 0,
            cur_tick: 0,
            cur_sample: 0,
            tick_prepared: false,
            stereo_mode: 0,
            chip_scale: compute_chip_scale(1, 0),
            out: ProgressiveOutputState::new(22050, total_rows * 1000, [true, false, false, false, false, false, false, false, false]),
        }
    }

    #[test]
    fn test_tick0_cmd_set_sr_preserves_instrument_vibrato() {
        let insts = vec![NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xA6,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 1,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 1,
        }];
        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            6
        ];
        // Note-on row with 0x06 CmdSetSr must still run instrument st_ptr vibrato on ticks > 0.
        rows[0] = NativeTrackerPreviewRow {
            note: GT2_NOTE_MIN + 48,
            inst: 1,
            cmd: GT2_CMD_SET_SR,
            data: 0xD4,
        };
        let mut state = make_unit_chunk_state(rows, insts, vec![], vec![], vec![0x02], vec![0x20]);

        state.step_gt2_tick(0, 0, 6);
        let base_freq = state.chips[0].channels[0].freq;
        assert_eq!(state.chips[0].channels[0].sr, 0xD4);
        assert_eq!(state.chips[0].channels[0].st_ptr, 1);

        state.step_gt2_tick(0, 1, 6);
        let vib_freq = state.chips[0].channels[0].freq;
        assert_ne!(
            vib_freq, base_freq,
            "0x06 CmdSetSr on note-on row must not suppress instrument st_ptr vibrato"
        );
    }

    #[test]
    fn test_exec_wtbl_extended_fx_commands() {
        let insts = vec![NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xA6,
            gate_timer: 0x02,
            first_wave: 0x00,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let rows = vec![
            NativeTrackerPreviewRow {
                note: GT2_NOTE_MIN + 48,
                inst: 1,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
        ];
        // STBL: #1 = 0x0030 (fixed 48), #2 = 0x02,0x10 (vibrato speed 16)
        let st_l = vec![0x00, 0x02];
        let st_r = vec![0x30, 0x10];
        // WTBL:
        // 1: F1 01 (porta up from STBL #1 -> +48)
        // 2: F2 01 (porta down from STBL #1 -> -48)
        // 3: F3 01 (toneporta step toward target_freq by STBL #1)
        // 4: F4 02 (vibrato from STBL #2)
        // 5: FB A5 (filt_res = 0xA, filt_mask = 0x5)
        // 6: FC 77 (filt_cutoff = 0x77)
        // 7: F8 09 (jump wt_ptr -> 9)
        // 8: F1 00 (skipped by F8 09)
        // 9: FB 00 (stop filter -> ft_ptr=0, filt_mask=0)
        // 10: FF 00 (stop)
        let wt_l = vec![0xF1, 0xF2, 0xF3, 0xF4, 0xFB, 0xFC, 0xF8, 0xF1, 0xFB, 0xFF];
        let wt_r = vec![0x01, 0x01, 0x01, 0x02, 0xA5, 0x77, 0x09, 0x00, 0x00, 0x00];

        let mut state = make_unit_chunk_state(rows, insts, wt_l, wt_r, st_l, st_r);
        state.chips[0].channels[0].last_note = 48;
        state.chips[0].channels[0].wt_ptr = 1;

        // 1: F1 01
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].porta_speed, 0x30);

        // 2: F2 01
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].porta_speed, -0x30);

        // 3: F3 01
        state.chips[0].channels[0].freq = 1000;
        state.chips[0].channels[0].target_freq = 1100;
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].freq, 1000 + 0x30);

        // 4: F4 02
        let f_before_vib = state.chips[0].channels[0].freq;
        state.exec_wtbl(0, 0);
        assert_ne!(state.chips[0].channels[0].freq, f_before_vib);

        // 5: FB A5
        state.chips[0].ft_ptr = 3;
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].filt_res, 0x0A);
        assert_eq!(state.chips[0].filt_mask, 0x05);

        // 6: FC 77
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].filt_cutoff, 0x77);

        // 7: F8 09 -> wt_ptr becomes 9 (NOT 10)
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].wt_ptr, 9);

        // 9: FB 00 -> stops filter, advances to 10 (FF 00) -> 0
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].ft_ptr, 0);
        assert_eq!(state.chips[0].filt_mask, 0);
        assert_eq!(state.chips[0].channels[0].wt_ptr, 0);
    }

    #[test]
    fn silent_or_muted_modulator_exposes_oscillator_scope_and_live_ctrl_tracks_wtbl() {
        // 1. Direct StatefulSidChip HW-modulator tap test: V0 silent/muted while V1 uses TRI+RM (0x15)
        let mut sid = StatefulSidChip::new(false, 44100, false);
        sid.write_hw_voice(0, 0x10, 0x1800, 0x800, 0x00, 0xF0, 0.0); // muted TRI modulator, gate=0
        sid.write_hw_voice(1, 0x15, 0x2200, 0x800, 0x00, 0xF0, 1.0); // audible TRI+RM carrier on V1
        let mut min_v0 = f32::MAX;
        let mut max_v0 = f32::MIN;
        for _ in 0..256 {
            let (_, vs) = sid.render_hw_sample_with_voices();
            min_v0 = min_v0.min(vs[0]);
            max_v0 = max_v0.max(vs[0]);
        }
        assert!(max_v0 - min_v0 > 0.25, "Expected active modulator oscillator scope when V1 uses RM, span={}", max_v0 - min_v0);

        // 2. Progressive GT2 tracker buffer captures muted modulator scope AND live per-tick ctrl
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100_u32;
        let row_times = [0.0_f64, 0.20, 0.40];
        let chip_is_6581 = [false];
        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            6
        ]; // 3 voices * 2 rows
        // Row 0 on V0 (voice 0): muted note driving freq for V1
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 2, cmd: 0, data: 0 };
        // Row 0 on V1 (voice 1): note C-4 with Inst 1 (firstwave 0x11 -> WT step 1 switches to 0x15 TRI+RM)
        rows[2] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };

        let insts = vec![
            NativeTrackerPreviewInst {
                ad: 0x00,
                sr: 0xF0,
                gate_timer: 0x02,
                first_wave: 0x11,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 1,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00,
                sr: 0xF0,
                gate_timer: 0x02,
                first_wave: 0x11,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 0,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
        ];
        // WTBL: 1 = 0x15 (TRI+RM), 0x00; 2 = 0xFF 0x01
        let wt_l = vec![0x15u8, 0xFF];
        let wt_r = vec![0x00u8, 0x01];

        let total = load_sid_preview_chips_progressive_slices(
            1,
            &chip_is_6581,
            1,
            sr,
            1, // mute V0!
            2,
            &row_times,
            &rows,
            &insts,
            &wt_l,
            &wt_r,
            &[],
            &[],
            &[],
            &[],
            &[],
            &[],
            false,
        );
        assert!(total > 0);
        let _ = play_audio();
        crate::chipforge_audio_seek((sr as usize) / 10); // 100 ms in: after WTBL step 1

        let mut scope_v0 = [0.0_f32; 128];
        assert!(get_voice_scope(0, &mut scope_v0));
        assert!(scope_v0.iter().all(|&v| v == 0.0), "Live-muted V0 scope must be zeroed");
        assert!(get_voice_scope_at(0, (sr as usize) / 10, &mut scope_v0));
        assert!(scope_v0.iter().any(|&v| v.abs() > 0.02), "Muted modulator V0 should still display oscillator waveform in explicit-frame scope");

        let ctrl_v1 = get_voice_ctrl(1);
        assert!(ctrl_v1 >= 0 && (ctrl_v1 as u8 & 0x14) == 0x14, "Expected live V1 ctrl 0x14 (TRI+RM) from WTBL, got {ctrl_v1}");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn pattern_cmd_0x07_set_wave_updates_live_voice_ctrl() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        let row_times = [0.0f64, 0.12, 0.24];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: GT2_CMD_SET_WAVE, data: 0x21 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x41,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 2, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        let _ = play_audio();
        crate::chipforge_audio_seek((sr as usize) * 15 / 100); // 150ms -> row 1 active
        let ctrl_v0 = get_voice_ctrl(0);
        assert_eq!(ctrl_v0, 0x21, "GT2_CMD_SET_WAVE (0x07) should switch V0 wave to 0x21");
        crate::chipforge_audio_stop();
    }

    #[test]
    fn live_voice_mute_mask_mutes_mix_and_scope_without_rerender() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        let row_times = [0.0f64, 0.25];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 }, // V0: C-4
            NativeTrackerPreviewRow { note: 0x60 + 60, inst: 1, cmd: 0, data: 0 }, // V1: C-5
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },      // V2: rest
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 1, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);
        let gen_before = PLAYER.buffer_gen.load(Ordering::Acquire);
        assert!(play_audio());
        let probe_frame = (sr as usize) / 10;
        crate::chipforge_audio_seek(probe_frame);

        let data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();
        let (unmuted_l, unmuted_r) = data.sample_lr_with_mute(probe_frame, 0, 0);
        assert!(unmuted_l.abs() > 1e-4 || unmuted_r.abs() > 1e-4);

        let mut scope0 = [0.0_f32; 128];
        let mut scope1 = [0.0_f32; 128];
        let mut chip_scope = [0.0_f32; 128];
        let mut master_scope = [0.0_f32; 128];
        let mut master_bins = [0.0_f32; 48];
        assert!(get_voice_scope(0, &mut scope0));
        assert!(get_voice_scope(1, &mut scope1));
        assert!(get_chip_scope(0, &mut chip_scope));
        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(scope0.iter().any(|&v| v.abs() > 0.02));
        assert!(scope1.iter().any(|&v| v.abs() > 0.02));
        assert!(chip_scope.iter().any(|&v| v.abs() > 0.02));
        assert!(master_scope.iter().any(|&v| v.abs() > 1e-3));
        assert!(master_bins.iter().any(|&b| b > 0.05));

        // Mute V0 & V2 live without re-rendering (leaving only V1 active)
        crate::chipforge_audio_set_live_voice_mute_mask(0b101);
        assert_eq!(PLAYER.buffer_gen.load(Ordering::Acquire), gen_before);
        assert!(get_voice_scope(0, &mut scope0));
        assert!(scope0.iter().all(|&v| v == 0.0), "Muted V0 live scope must be zeroed");
        assert!(get_voice_scope(1, &mut scope1));
        assert!(scope1.iter().any(|&v| v.abs() > 0.02), "Unmuted V1 live scope must stay active");

        assert!(get_chip_scope(0, &mut chip_scope));
        assert!(chip_scope.iter().any(|&v| v.abs() > 0.02), "Chip scope must remain active when V1 is unmuted");
        let chip_rms: f32 = (chip_scope.iter().map(|v| v * v).sum::<f32>() / chip_scope.len() as f32).sqrt();
        let v1_rms: f32 = (scope1.iter().map(|v| v * v).sum::<f32>() / scope1.len() as f32).sqrt();
        assert!((chip_rms - v1_rms).abs() < 0.08, "Chip scope with 1 of 2 voices muted should match V1 RMS (chip={chip_rms}, v1={v1_rms})");

        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(master_scope.iter().any(|&v| v.abs() > 1e-3), "Master scope must remain active when V1 is unmuted");
        assert!(master_bins.iter().any(|&b| b > 0.05), "Master FFT must remain active when V1 is unmuted");

        let (v0_only_l, _) = data.sample_lr_with_mute(probe_frame, 0b110, 0);
        let (v1_only_l, v1_only_r) = data.sample_lr_with_mute(probe_frame, 0b101, 0);
        let expected_v1 = soft_limit_sample(data.voice_mix_sample_f32(1, probe_frame));
        assert!((v1_only_l - expected_v1).abs() < 1e-5, "v1_only_l={v1_only_l}, expected={expected_v1}");
        assert!((v1_only_r - expected_v1).abs() < 1e-5, "v1_only_r={v1_only_r}, expected={expected_v1}");
        assert!(
            ((v0_only_l + v1_only_l) - unmuted_l).abs() < 0.01,
            "Sum of soloed V0+V1 ({}) should match unmuted hardware mix ({unmuted_l})",
            v0_only_l + v1_only_l
        );

        // Mute all 3 voices -> silent mix & zeroed voice/chip/master scopes + FFT bins
        crate::chipforge_audio_set_live_voice_mute_mask(0b111);
        assert_eq!(data.sample_lr_with_mute(probe_frame, 0b111, 0), (0.0, 0.0));
        assert!(get_voice_scope(1, &mut scope1));
        assert!(scope1.iter().all(|&v| v == 0.0));
        assert!(get_chip_scope(0, &mut chip_scope));
        assert!(chip_scope.iter().all(|&v| v == 0.0), "Chip scope must be zeroed when all voices are muted");
        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(master_scope.iter().all(|&v| v == 0.0), "Master scope must be zeroed when all voices are muted");
        assert!(master_bins.iter().all(|&b| b == 0.0), "Master FFT bins must be zeroed when all voices are muted");

        // Unmute V0+V1 live -> V0 scope & chip/master scopes return immediately without re-render
        crate::chipforge_audio_set_live_voice_mute_mask(0);
        assert_eq!(PLAYER.buffer_gen.load(Ordering::Acquire), gen_before);
        assert!(get_voice_scope(0, &mut scope0));
        assert!(scope0.iter().any(|&v| v.abs() > 0.02));
        assert!(get_chip_scope(0, &mut chip_scope));
        assert!(chip_scope.iter().any(|&v| v.abs() > 0.02));
        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(master_scope.iter().any(|&v| v.abs() > 1e-3));
        assert!(master_bins.iter().any(|&b| b > 0.05));

        crate::chipforge_audio_stop();
    }

    #[test]
    fn live_mute_and_solo_preserve_sid_filter_and_boundary_fades() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);

        let sr = 22050_u32;
        let total_rows = 8_usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF4,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let wt_l = [0x21_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];
        let ft_l = [0x90_u8, 0x00, 0xFF]; // LP mode, cutoff=0x0C, stop
        let ft_r = [0x01_u8, 0x0C, 0x00]; // filter only voice 0 (mask=0x01)
        let chip_is_6581 = [false];

        let mut rows = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        // V0: C-4 filtered by FTBL #1 (LP @ 0x0C ~548 Hz)
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_SET_FILTER_PTR, data: 1 };
        // V1: C-5 unfiltered (bypassed)
        rows[total_rows] = NativeTrackerPreviewRow { note: 0x60 + 60, inst: 1, cmd: 0, data: 0 };

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, total_rows, &row_times, &rows, &insts,
            &wt_l, &wt_r, &[], &[], &ft_l, &ft_r, &[], &[], false,
        );
        assert!(total > 6000);
        wait_for_progressive_done(total);

        let data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();

        // 1. Boundary fade parity: frame 0 and last frame must be zero on both full mix and soloed V0
        assert_eq!(data.sample_lr_with_mute(0, 0, 0), (0.0, 0.0));
        assert_eq!(data.sample_lr_with_mute(0, 0b110, 0), (0.0, 0.0));
        assert_eq!(data.sample_lr_with_mute(total - 1, 0, 0), (0.0, 0.0));
        assert_eq!(data.sample_lr_with_mute(total - 1, 0b110, 0), (0.0, 0.0));

        // 2. Soloing filtered V0 (`mute_mask = 0b110`) must preserve LP filter attenuation (>1500 Hz)
        // compared to raw pre-filter oscilloscope tap `voice_sample_f32(0, f) * compute_chip_scale(1, 0)`
        let chip_scale_1s = compute_chip_scale(1, 0);
        const FFT_N: usize = 2048;
        let start_f = 4000usize;
        let mut solo_in = vec![0.0_f32; FFT_N];
        let mut raw_in = vec![0.0_f32; FFT_N];
        let mut solo_sq = 0.0_f64;
        for i in 0..FFT_N {
            let f = start_f + i;
            let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
            let (sl, sr_s) = data.sample_lr_with_mute(f, 0b110, 0);
            let solo_m = 0.5 * (sl + sr_s);
            solo_sq += (solo_m * solo_m) as f64;
            solo_in[i] = solo_m * win;
            raw_in[i] = data.voice_sample_f32(0, f) * chip_scale_1s * win;
        }
        let solo_rms = (solo_sq / FFT_N as f64).sqrt() as f32;
        assert!(solo_rms > 0.01, "Soloed filtered V0 must be audible (rms={solo_rms})");

        let mut planner = RealFftPlanner::<f32>::new();
        let r2c = planner.plan_fft_forward(FFT_N);
        let mut spec_solo = r2c.make_output_vec();
        let mut spec_raw = r2c.make_output_vec();
        r2c.process(&mut solo_in, &mut spec_solo).unwrap();
        r2c.process(&mut raw_in, &mut spec_raw).unwrap();
        let bin_hz = sr as f32 / FFT_N as f32;
        let min_k = ((1500.0 / bin_hz).ceil() as usize).max(1);
        let hf_solo: f32 = spec_solo.iter().skip(min_k).map(|c| c.norm_sqr()).sum();
        let hf_raw: f32 = spec_raw.iter().skip(min_k).map(|c| c.norm_sqr()).sum();
        assert!(hf_raw > 0.1, "Raw pre-filter sawtooth must have strong HF energy (hf_raw={hf_raw})");
        assert!(
            hf_solo < hf_raw * 0.15,
            "Soloed V0 mix must retain SID LP filter attenuation vs raw pre-filter tap (hf_solo={hf_solo}, hf_raw={hf_raw})"
        );

        // 3. Unmuted V1 (bypassed) + muted V0 must restore V1 HF energy
        let mut v1_in = vec![0.0_f32; FFT_N];
        for i in 0..FFT_N {
            let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
            let (l, r) = data.sample_lr_with_mute(start_f + i, 0b101, 0);
            v1_in[i] = 0.5 * (l + r) * win;
        }
        let mut spec_v1 = r2c.make_output_vec();
        r2c.process(&mut v1_in, &mut spec_v1).unwrap();
        let hf_v1: f32 = spec_v1.iter().skip(min_k).map(|c| c.norm_sqr()).sum();
        assert!(hf_v1 > hf_solo * 5.0, "Unfiltered V1 solo should have much higher HF than LP V0 (hf_v1={hf_v1}, hf_solo={hf_solo})");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn ntsc_flag_threads_ntsc_fps_into_chip_scheduler() {
        let row_times = [0.0_f64, 0.20, 0.40];
        let (pal_sched, _) = build_tracker_row_schedule(&row_times, 2, 44100, 1, false);
        let (ntsc_sched, _) = build_tracker_row_schedule(&row_times, 2, 44100, 1, true);
        assert_eq!(pal_sched[0].n_ticks, 10);
        assert_eq!(ntsc_sched[0].n_ticks, 12);

        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 22050_u32;
        let chip_is_6581 = [0_u8];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let song = NativeTrackerPreviewSong {
            num_sids: 1,
            multispeed: 1,
            sample_rate: sr,
            muted_voice_mask: 0,
            is_ntsc: 1,
            _pad0: 0,
            chip_is_6581: chip_is_6581.as_ptr(),
            total_rows: 2,
            row_times: row_times.as_ptr(),
            rows: rows.as_ptr(),
            insts: insts.as_ptr(),
            num_insts: insts.len(),
            wt_l: std::ptr::null(),
            wt_r: std::ptr::null(),
            wt_len: 0,
            pt_l: std::ptr::null(),
            pt_r: std::ptr::null(),
            pt_len: 0,
            ft_l: std::ptr::null(),
            ft_r: std::ptr::null(),
            ft_len: 0,
            st_l: std::ptr::null(),
            st_r: std::ptr::null(),
            st_len: 0,
        };
        let frames = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert_eq!(frames, (0.40 * sr as f64).round() as usize);
        wait_for_progressive_done(frames);
        crate::chipforge_audio_stop();
    }

    #[test]
    fn mos6581_filter_toggle_during_live_solo_matches_chip_filter_without_dc_mismatch() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [true];
        let row_times = [0.0f64, 0.10, 0.25, 0.40];
        let ft_l = [0x90u8, 0x00, 0xFF];
        let ft_r = [0x41u8, 0x38, 0x00];
        let insts = [
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x11,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x41,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];

        // 1. Reference: V0 alone through real MOS 6581 chip filter (`mute_mask = 0`), channel-major [ch][row]
        let rows_v0_only = [
            // Ch 0 (rows 0..3)
            NativeTrackerPreviewRow { note: 0x60 + 36, inst: 1, cmd: 0x0B, data: 0x00 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0A, data: 0x01 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0B, data: 0x00 },
            // Ch 1 (rows 0..3)
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            // Ch 2 (rows 0..3)
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let total_ref = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 3, &row_times, &rows_v0_only, &insts,
            &[], &[], &[], &[], &ft_l, &ft_r, &[], &[], false,
        );
        wait_for_progressive_done(total_ref);
        let ref_data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();
        let ref_samples: Vec<f32> = (0..total_ref).map(|f| ref_data.sample_lr(f).0).collect();

        // 2. Multi-voice 6581 track (V0 + loud V1 at Ch 1 Row 0 = index 3) with V0 soloed via 0b110
        let mut rows_multi = rows_v0_only;
        rows_multi[3] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 2, cmd: 0, data: 0 };
        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0b110, 3, &row_times, &rows_multi, &insts,
            &[], &[], &[], &[], &ft_l, &ft_r, &[], &[], false,
        );
        assert_eq!(total, total_ref);
        wait_for_progressive_done(total);
        let data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();

        // Continuous clocking of voice_filters + voice_extfilts keeps solo V0 parity with
        // real chip filter across bypass -> LP -> bypass transitions (no -voice_dc step mismatch)
        let mut max_diff = 0.0_f32;
        for f in 0..total {
            let solo = data.sample_lr_with_mute(f, 0b110, 0).0;
            max_diff = max_diff.max((solo - ref_samples[f]).abs());
        }
        assert!(
            max_diff < 0.03,
            "MOS 6581 live-solo voice filter must match single-voice chip filter parity across filter switches (max_diff={max_diff})"
        );
        crate::chipforge_audio_stop();
    }

    #[test]
    fn get_chip_regs_and_at_expose_d400_d418_across_multi_sid() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false, true, false];
        let row_times = [0.0f64, 0.16, 0.32];
        // FTBL: 1 = LP ($90), Res=5, Mask=V1+V2 ($53), 2 = Cutoff $80, 3 = Jump 0 (stop)
        let ft_l = [0x90u8, 0x00, 0xFF];
        let ft_r = [0x53u8, 0x80, 0x00];
        // PTBL: 1 = Set pulse $0600 (0x86, 0x00), 2 = Jump 0
        let pt_l = [0x86u8, 0xFF];
        let pt_r = [0x00u8, 0x00];

        let insts = [
            // Inst 1: V0 lead on SID1 with PTBL + FTBL
            NativeTrackerPreviewInst {
                ad: 0x19, sr: 0xA6, gate_timer: 0x02, first_wave: 0x41,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 1, ft_ptr: 1, st_ptr: 0,
            },
            // Inst 2: Bass on SID2 without filter
            NativeTrackerPreviewInst {
                ad: 0x24, sr: 0x82, gate_timer: 0x02, first_wave: 0x21,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            // Inst 3: Pad on SID3 with wave $11
            NativeTrackerPreviewInst {
                ad: 0x55, sr: 0xF4, gate_timer: 0x02, first_wave: 0x11,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];

        // 9 channels * 2 rows (channel-major)
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 9 * 2];
        // SID1 V0 (ch 0): C-4 (0x60 + 48) + Inst 1; row 1: master vol $D09
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows[1] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0D, data: 0x09 };
        // SID2 V0 (ch 3): C-3 (0x60 + 36) + Inst 2; row 1: set wave $81
        rows[3 * 2] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 2, cmd: 0, data: 0 };
        rows[3 * 2 + 1] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: GT2_CMD_SET_WAVE, data: 0x81 };
        // SID3 V0 (ch 6): C-5 (0x60 + 60) + Inst 3
        rows[6 * 2] = NativeTrackerPreviewRow { note: 0x60 + 60, inst: 3, cmd: 0, data: 0 };

        let total = load_sid_preview_chips_progressive_slices(
            3, &chip_is_6581, 1, sr, 0, 2, &row_times, &rows, &insts,
            &[], &[], &pt_l, &pt_r, &ft_l, &ft_r, &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let f_row0 = (sr as usize) / 20; // 50ms -> row 0
        let f_row1 = (sr as usize) / 4;  // 250ms -> row 1

        // Offline get_chip_regs_at works even before play_audio()
        let mut r0_chip0 = [0u8; 25];
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs_at(f_row0, 0, r0_chip0.as_mut_ptr(), 25) },
            1
        );
        let expected_c4_freq = gt2_note_to_freq_word(48).to_le_bytes();
        assert_eq!(r0_chip0[0], expected_c4_freq[0]);
        assert_eq!(r0_chip0[1], expected_c4_freq[1]);
        assert_eq!(u16::from_le_bytes([r0_chip0[2], r0_chip0[3]]), 0x0600);
        assert_eq!(r0_chip0[4], 0x41); // ctrl
        assert_eq!(r0_chip0[5], 0x19); // AD
        assert_eq!(r0_chip0[6], 0xA6); // SR
        assert_eq!(r0_chip0[21], 0x00); // CutLo
        assert_eq!(r0_chip0[22], 0x80); // CutHi
        assert_eq!(r0_chip0[23], 0x53); // Res=5, Mask=V1+V2
        assert_eq!(r0_chip0[24], 0x1F); // LP ($10) | Vol $F

        // SID2 and SID3 at row 0 have distinct voice/filter registers
        let r0_chip1 = get_chip_regs_at(1, f_row0).expect("SID2 regs should be available");
        let expected_c3_freq = gt2_note_to_freq_word(36).to_le_bytes();
        assert_eq!([r0_chip1[0], r0_chip1[1]], expected_c3_freq);
        assert_eq!(r0_chip1[4], 0x21);
        assert_eq!(r0_chip1[5], 0x24);
        assert_eq!(r0_chip1[6], 0x82);
        assert_eq!(r0_chip1[23], 0x00); // No filter on SID2

        let r0_chip2 = get_chip_regs_at(2, f_row0).expect("SID3 regs should be available");
        let expected_c5_freq = gt2_note_to_freq_word(60).to_le_bytes();
        assert_eq!([r0_chip2[0], r0_chip2[1]], expected_c5_freq);
        assert_eq!(r0_chip2[4], 0x11);
        assert_eq!(r0_chip2[5], 0x55);
        assert_eq!(r0_chip2[6], 0xF4);

        // Out-of-range chip or short buffer returns 0 / None
        assert!(get_chip_regs_at(3, f_row0).is_none());
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs_at(f_row0, 0, r0_chip0.as_mut_ptr(), 24) },
            0
        );

        // Live playback + seek updates chipforge_audio_get_chip_regs
        assert!(play_audio());
        crate::chipforge_audio_seek(f_row1);
        let mut r1_chip0 = [0u8; 25];
        let mut r1_chip1 = [0u8; 25];
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs(0, r1_chip0.as_mut_ptr(), 25) },
            1
        );
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs(1, r1_chip1.as_mut_ptr(), 25) },
            1
        );
        assert_eq!(r1_chip0[24], 0x19); // LP ($10) | Vol $9 from row 1 cmd 0x0D
        assert_eq!(r1_chip1[4], 0x81);  // Wave $81 on SID2 from row 1 cmd 0x07

        crate::chipforge_audio_stop();
    }

    #[test]
    fn inline_arpeggio_0xy_cycles_pitch_per_tick_and_restores_base_note() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz, multispeed 1 => 0.02s/tick (882 samples/tick).
        // Row 0 = 5 ticks (0.10s) so row 0 ends on tick 4 (offset +3); Row 1 = 4 ticks (0.08s) with 000 must restore C-4!
        let row_times = [0.0f64, 0.10, 0.18];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09, sr: 0xF0, gate_timer: 0x82, first_wave: 0x41,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0 row 0: C-4 (48) + 037 (0, +3, +7); row 1: rest + 000
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NONE, data: 0x37 };
        rows[1] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: GT2_CMD_NONE, data: 0x00 };

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 2, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let freq_at_tick = |t_sec: f64| -> u16 {
            let f = (t_sec * sr as f64).round() as usize;
            let regs = get_chip_regs_at(0, f).expect("regs must exist");
            u16::from_le_bytes([regs[0], regs[1]])
        };

        assert_eq!(freq_at_tick(0.01), gt2_note_to_freq_word(48), "tick 0 => +0 (C-4)");
        assert_eq!(freq_at_tick(0.03), gt2_note_to_freq_word(51), "tick 1 => +3 (D#4)");
        assert_eq!(freq_at_tick(0.05), gt2_note_to_freq_word(55), "tick 2 => +7 (G-4)");
        assert_eq!(freq_at_tick(0.07), gt2_note_to_freq_word(48), "tick 3 => +0 (C-4)");
        assert_eq!(freq_at_tick(0.09), gt2_note_to_freq_word(51), "tick 4 => +3 (D#4)");
        assert_eq!(freq_at_tick(0.11), gt2_note_to_freq_word(48), "row 1 tick 0 (000) must restore base C-4");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn note_delay_gxx_defers_gate_until_delay_tick_and_skips_over_tempo() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick; 6 ticks per row (0.12s/row)
        let row_times = [0.0f64, 0.12, 0.24];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09, sr: 0xF0, gate_timer: 0x02, first_wave: 0x41,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0 row 0: C-4 with G03 (gate off at ticks 0..2, on at tick 3..5)
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NOTE_DELAY, data: 0x03 };
        // V1 row 0: C-4 normal; row 1: E-4 with G08 (>= 6 ticks => skipped, keeps C-4!)
        rows[2] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows[3] = NativeTrackerPreviewRow { note: 0x60 + 52, inst: 1, cmd: GT2_CMD_NOTE_DELAY, data: 0x08 };

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 2, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        // V0: gate bit 0 must be OFF at ticks 0, 1, 2 and ON at tick 3
        for t in [0.01, 0.03, 0.05] {
            assert_eq!(regs_at(t)[4] & 0x01, 0, "V0 gate must be OFF before G03 delay tick at t={t}");
        }
        let r_on = regs_at(0.07);
        assert_eq!(r_on[4] & 0x01, 1, "V0 gate must turn ON at G03 tick 3");
        assert_eq!(u16::from_le_bytes([r_on[0], r_on[1]]), gt2_note_to_freq_word(48));

        // V1: row 1 G08 (>= 6 ticks) must skip E-4 trigger and retain C-4 frequency
        let r_v1_row1 = regs_at(0.15);
        assert_eq!(
            u16::from_le_bytes([r_v1_row1[7], r_v1_row1[8]]),
            gt2_note_to_freq_word(48),
            "G08 >= tempo (6) must skip trigger and keep previous C-4"
        );

        crate::chipforge_audio_stop();
    }

    #[test]
    fn note_cut_sxx_clears_gate_bit_at_exact_tick_across_multispeed() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz with multispeed = 2 => 100 Hz ticks (0.01s/tick = 441 samples/tick), 0.06s = 6 ticks/row
        let row_times = [0.0f64, 0.06, 0.12];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09, sr: 0xF0, gate_timer: 0x82, first_wave: 0x41,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0 row 0: C-4 + S02 (gate ON at ticks 0, 1; OFF at tick 2..5)
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NOTE_CUT, data: 0x02 };
        // V1 row 0: D-4 + S00 (immediate cut at tick 0)
        rows[2] = NativeTrackerPreviewRow { note: 0x60 + 50, inst: 1, cmd: GT2_CMD_NOTE_CUT, data: 0x00 };

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 2, sr, 0, 2, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        assert_eq!(regs_at(0.005)[4] & 0x01, 1, "V0 S02 tick 0 must have gate ON");
        assert_eq!(regs_at(0.015)[4] & 0x01, 1, "V0 S02 tick 1 must have gate ON");
        assert_eq!(regs_at(0.025)[4] & 0x01, 0, "V0 S02 tick 2 must cut gate OFF");
        assert_eq!(regs_at(0.045)[4] & 0x01, 0, "V0 S02 tick 4 must stay gate OFF");
        assert_eq!(regs_at(0.005)[7 + 4] & 0x01, 0, "V1 S00 tick 0 must cut gate immediately");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn live_synth_cmd_note_on_velocity_and_update_params_roundtrip() {
        let mut g = SidGenome::default();
        g.ad = 0x00;
        g.sr = 0xF0;
        g.firstwave = 0x41;
        g.wt_len = 1;
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0x00;
        g.wt_loop = -1;
        g.pt_init = 0x0800;

        let mut fs = FilterSpec::default();
        fs.filt_enabled = 1;
        fs.filt_mode = 0x90;
        fs.filt_cutoff = 0x38;
        fs.filt_res = 3;
        fs.filt_voice_mask = 0x01;

        let note = SidPreviewNote {
            start_sec: 0.0,
            dur_sec: 1.0,
            pitch: 60,
            dyn_val: 0.95,
            genome: g,
            filter: fs,
            has_filter: 1,
        };

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        apply_live_synth_cmd(
            &mut synth,
            LiveSynthCmd::NoteOn {
                note,
                inst_id: 4,
                velocity: 0.5,
                is_6581: false,
                multispeed: 1,
                auto_release_sec: 0.0,
            },
        );
        assert!(synth.is_any_active());

        let mut peak = 0.0f32;
        for _ in 0..4410 {
            peak = peak.max(synth.render_sample(44100).abs());
        }
        assert!(peak > 0.02, "live cmd NoteOn should produce audible output, got {peak}");

        g.ad = 0x15;
        g.sr = 0xC6;
        fs.filt_cutoff = 0xA0;
        apply_live_synth_cmd(
            &mut synth,
            LiveSynthCmd::UpdateParams {
                inst_id: 4,
                patch: SidSynthPatch {
                    genome: g,
                    filter: fs,
                    has_filter: 1,
                },
            },
        );
        assert!(synth.is_any_active());

        apply_live_synth_cmd(&mut synth, LiveSynthCmd::NoteOff { pitch: 60 });
        for _ in 0..44100 {
            let _ = synth.render_sample(44100);
        }
        assert!(!synth.is_any_active(), "NoteOff should release and deactivate voice after release tail");
    }

    #[test]
    fn note_delay_g01_after_held_note_triggers_full_hard_restart() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick; 6 ticks/row (0.12s/row)
        let row_times = [0.0f64, 0.12, 0.24, 0.36];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x41,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 3];
        // V0 row 0: C-4 held; row 1: E-4 with G01; row 2: G-4 with G02
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows[1] = NativeTrackerPreviewRow {
            note: 0x60 + 52,
            inst: 1,
            cmd: GT2_CMD_NOTE_DELAY,
            data: 0x01,
        };
        rows[2] = NativeTrackerPreviewRow {
            note: 0x60 + 55,
            inst: 1,
            cmd: GT2_CMD_NOTE_DELAY,
            data: 0x02,
        };

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 3, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        // Row 0 tick 5 (0.11s): still held (next_row is G01 delayed, so row 0 doesn't gate off)
        let r0_t5 = regs_at(0.11);
        assert_eq!(r0_t5[4] & 0x01, 1, "Row 0 must remain gated before G01 row");

        // Row 1 (0.12s..0.24s) tick 0 (0.13s): G01 must run Hard Restart (gate=0, AD=00, SR=00)
        let r1_t0 = regs_at(0.13);
        assert_eq!(r1_t0[4] & 0x01, 0, "G01 tick 0 must drop gate bit for Hard Restart");
        assert_eq!(r1_t0[5], 0x00, "G01 tick 0 HR must zero AD");
        assert_eq!(r1_t0[6], 0x00, "G01 tick 0 HR must zero SR");

        // Row 1 tick 1 (0.15s): G01 triggers E-4 (gate=1, AD=09, SR=F0)
        let r1_t1 = regs_at(0.15);
        assert_eq!(r1_t1[4] & 0x01, 1, "G01 tick 1 must re-trigger gate ON");
        assert_eq!(r1_t1[5], 0x09);
        assert_eq!(r1_t1[6], 0xF0);
        assert_eq!(u16::from_le_bytes([r1_t1[0], r1_t1[1]]), gt2_note_to_freq_word(52));

        // Row 2 (0.24s..0.36s): G02 with hr_ticks=2 must run full 2 HR ticks at tick 0 and tick 1
        let r2_t0 = regs_at(0.25);
        let r2_t1 = regs_at(0.27);
        let r2_t2 = regs_at(0.29);
        assert_eq!(r2_t0[4] & 0x01, 0, "G02 tick 0 must run HR tick 1/2");
        assert_eq!(r2_t0[5], 0x00);
        assert_eq!(r2_t1[4] & 0x01, 0, "G02 tick 1 must run HR tick 2/2");
        assert_eq!(r2_t1[5], 0x00);
        assert_eq!(r2_t2[4] & 0x01, 1, "G02 tick 2 must trigger G-4");
        assert_eq!(u16::from_le_bytes([r2_t2[0], r2_t2[1]]), gt2_note_to_freq_word(55));

        crate::chipforge_audio_stop();
    }

    #[test]
    fn inline_arp_0xy_before_tone_porta_3xx_starts_from_base_note_and_preserves_wtbl_pitch() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick. Row 0 = 5 ticks (0.10s, ends on tick 4 = +3), Row 1 = 4 ticks (0.08s)
        let row_times = [0.0f64, 0.10, 0.18];
        // Speed table entry 1 = 0x0040 (64 freq units/tick)
        let st_l = [0x00u8];
        let st_r = [0x40u8];
        // WTBL for Inst 2: step 1 sets relative +12 semitones, step 2 stops
        let wt_l = [0x41u8, 0xFF];
        let wt_r = [0x0Cu8, 0x00];
        let insts = [
            NativeTrackerPreviewInst {
                ad: 0x09,
                sr: 0xF0,
                gate_timer: 0x82,
                first_wave: 0x41,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 0,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x09,
                sr: 0xF0,
                gate_timer: 0x82,
                first_wave: 0x41,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 1,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
        ];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0: Row 0 C-4 (48) + 037 (tick 4 ends on +3 = D#4); Row 1 G-4 (55) + 301 (tone-porta from C-4!)
        rows[0] = NativeTrackerPreviewRow {
            note: 0x60 + 48,
            inst: 1,
            cmd: GT2_CMD_NONE,
            data: 0x37,
        };
        rows[1] = NativeTrackerPreviewRow {
            note: 0x60 + 55,
            inst: 0,
            cmd: GT2_CMD_TONE_PORTA,
            data: 0x01,
        };
        // V1: Row 0 C-4 (48) + Inst 2 (WTBL +12 on tick 1) + 037; Row 1 rest + 037
        rows[2] = NativeTrackerPreviewRow {
            note: 0x60 + 48,
            inst: 2,
            cmd: GT2_CMD_NONE,
            data: 0x37,
        };
        rows[3] = NativeTrackerPreviewRow {
            note: 0xBD,
            inst: 0,
            cmd: GT2_CMD_NONE,
            data: 0x37,
        };

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 2, &row_times, &rows, &insts,
            &wt_l, &wt_r, &[], &[], &[], &[], &st_l, &st_r, false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let v0_freq_at = |t_sec: f64| -> u16 {
            let f = (t_sec * sr as f64).round() as usize;
            let regs = get_chip_regs_at(0, f).expect("regs must exist");
            u16::from_le_bytes([regs[0], regs[1]])
        };
        let v1_freq_at = |t_sec: f64| -> u16 {
            let f = (t_sec * sr as f64).round() as usize;
            let regs = get_chip_regs_at(0, f).expect("regs must exist");
            u16::from_le_bytes([regs[7], regs[8]])
        };

        // V0: Row 0 tick 4 was D#4 (51). Row 1 tick 0 (301) must start from base C-4 (48), NOT D#4!
        let base_c4 = gt2_note_to_freq_word(48);
        assert_eq!(v0_freq_at(0.09), gt2_note_to_freq_word(51));
        assert_eq!(
            v0_freq_at(0.11),
            base_c4,
            "3xx after 0xy must start portamento from un-shifted base note C-4"
        );
        assert_eq!(
            v0_freq_at(0.13),
            base_c4 + 0x40,
            "301 tick 1 must step +0x40 from base C-4"
        );

        // V1: Tick 0 is C-4 (48), tick 1..4 use WTBL +12 (60) + arp offset (3, 7, 0, 3)
        assert_eq!(v1_freq_at(0.01), gt2_note_to_freq_word(48), "V1 tick 0 => C-4");
        assert_eq!(v1_freq_at(0.03), gt2_note_to_freq_word(63), "V1 tick 1 => C-5 + 3");
        assert_eq!(v1_freq_at(0.05), gt2_note_to_freq_word(67), "V1 tick 2 => C-5 + 7");
        assert_eq!(
            v1_freq_at(0.07),
            gt2_note_to_freq_word(60),
            "V1 tick 3 (%3==0) must preserve WTBL +12 (C-5) rather than clobbering to C-4"
        );

        crate::chipforge_audio_stop();
    }

    #[test]
    fn pattern_cmd_0x07_set_wave_not_clobbered_by_tick0_exec_wtbl() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        let row_times = [0.0f64, 0.12];
        // V0: Inst 1 (FirstWave=0, WtPtr=1 -> [0x41/0x00, 0x81/0x03, 0xFF/0x00]) + 721 on tick 0
        // V1: Inst 2 (FirstWave=0, WtPtr=4 -> [0x41/0x00, 0xFF/0x00]) + 711 on tick 0
        let wt_l = [0x41u8, 0x81, 0xFF, 0x41, 0xFF];
        let wt_r = [0x00u8, 0x03, 0x00, 0x00, 0x00];
        let insts = [
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x00,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x00,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 4, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_SET_WAVE, data: 0x21 },
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 2, cmd: GT2_CMD_SET_WAVE, data: 0x11 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 1, &row_times, &rows, &insts,
            &wt_l, &wt_r, &[], &[], &[], &[], &[], &[], false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let f_tick0 = (0.01 * sr as f64).round() as usize;
        let f_tick1 = (0.03 * sr as f64).round() as usize;
        let regs_t0 = get_chip_regs_at(0, f_tick0).expect("tick 0 regs");
        let regs_t1 = get_chip_regs_at(0, f_tick1).expect("tick 1 regs");

        assert_eq!(regs_t0[4], 0x21, "Tick-0 721 must not be overwritten by FirstWave=0 WTBL step 1 (0x41)");
        assert_eq!(regs_t1[4], 0x81, "Tick-1 WTBL step 2 (0x81) should still advance after tick-0 721");
        assert_eq!(u16::from_le_bytes([regs_t1[0], regs_t1[1]]), gt2_note_to_freq_word(51), "WTBL step 2 +3 offset");

        assert_eq!(regs_t0[11], 0x11, "V1 tick-0 711 must not be overwritten by 1-step WTBL (0x41)");
        assert_eq!(regs_t1[11], 0x11, "V1 tick-1 must remain 0x11 because WTBL step 1 already consumed on tick 0");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn wtbl_fa_runs_filterexec_same_tick_and_f4_vibrato_parity() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick; 6 ticks/row (0.12s/row)
        let row_times = [0.0f64, 0.12];
        // STBL #1 = 0x84, 0x04 (calc vib cmp=4, shift=4)
        let st_l = [0x84u8];
        let st_r = [0x04u8];
        // FTBL:
        // 1: 90 21 (LP, res=2, mask=1), 2: 00 40 (cut=0x40), 3: FF 00
        // 4: C0 72 (HP, res=7, mask=2), 5: 00 98 (cut=0x98), 6: FF 00
        let ft_l = [0x90u8, 0x00, 0xFF, 0xC0, 0x00, 0xFF];
        let ft_r = [0x21u8, 0x40, 0x00, 0x72, 0x98, 0x00];
        // WTBL:
        // Inst 1 (FirstWave=0x41, StPtr=1, VibDelay=1, WtPtr=1):
        //   1: F4 01 (steps vib once on tick 1 — must NOT double-step with st_ptr=1!)
        //   2: F4 00 (stops st_ptr vibrato on tick 2)
        //   3: FA 04 (jumps FTBL to row 4 -> takes effect on tick 3!)
        //   4: FE 00
        let wt_l = [0xF4u8, 0xF4, 0xFA, 0xFE];
        let wt_r = [0x01u8, 0x00, 0x04, 0x00];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x82,
            first_wave: 0x41,
            vib_delay: 1,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 1,
            st_ptr: 1,
        }];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NONE, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];

        let total = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0, 1, &row_times, &rows, &insts,
            &wt_l, &wt_r, &[], &[], &ft_l, &ft_r, &st_l, &st_r, false,
        );
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        let base_freq = gt2_note_to_freq_word(48);
        let (_, expected_vib_spd) = calc_gt2_vibrato_speed(48, st_l[0], st_r[0]);

        // Tick 0: FirstWave=0x41 skips WTBL; freq == base_freq; FTBL row 1 (cut=0x40, res=2, mask=1)
        let r0 = regs_at(0.01);
        assert_eq!(u16::from_le_bytes([r0[0], r0[1]]), base_freq);
        assert_eq!(r0[22], 0x40);
        assert_eq!(r0[23], 0x21);

        // Tick 1: WTBL F4 01 steps vibrato ONCE (must NOT double-step via st_ptr=1!)
        let r1 = regs_at(0.03);
        let f1 = u16::from_le_bytes([r1[0], r1[1]]) as i32;
        assert_eq!(
            (f1 - base_freq as i32).abs(),
            expected_vib_spd,
            "WTBL $F4 > 0 with st_ptr > 0 must step vibrato exactly once per tick"
        );

        // Tick 2: WTBL F4 00 clears st_ptr vibrato -> freq holds steady at f1 on tick 2 & tick 3
        let r2 = regs_at(0.05);
        assert_eq!(u16::from_le_bytes([r2[0], r2[1]]) as i32, f1);

        // Tick 3: WTBL FA 04 triggers FTBL row 4 on the SAME tick (cut=0x98, res=7, mask=2, HP=0x40)
        let r3 = regs_at(0.07);
        assert_eq!(u16::from_le_bytes([r3[0], r3[1]]) as i32, f1);
        assert_eq!(r3[22], 0x98);
        assert_eq!(r3[23], 0x72);
        assert_eq!(r3[24] & 0x70, 0x40);

        crate::chipforge_audio_stop();
    }

    #[test]
    fn export_current_wav_respects_live_voice_mute_mask() {
        let _guard = AUDIO_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        PLAYER.stream_started.store(true, Ordering::SeqCst);
        let sr = 22050_u32;
        let row_times = [0.0_f64, 0.25, 0.50];
        let chip_is_6581 = [false];
        // Channel-major [ch][row]: V0 plays a loud saw note, V1 & V2 are completely silent.
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];

        let read_max_abs = |path: &std::path::Path| -> i16 {
            let bytes = std::fs::read(path).expect("read exported wav");
            assert!(bytes.len() > 44);
            bytes[44..]
                .chunks_exact(2)
                .map(|c| i16::from_le_bytes([c[0], c[1]]).saturating_abs())
                .max()
                .unwrap_or(0)
        };

        struct StemTestCleanup(std::path::PathBuf, std::path::PathBuf);
        impl Drop for StemTestCleanup {
            fn drop(&mut self) {
                crate::chipforge_audio_stop();
                let _ = std::fs::remove_file(&self.0);
                let _ = std::fs::remove_file(&self.1);
            }
        }

        let tmp = std::env::temp_dir();
        let pid = std::process::id();
        let p_v0 = tmp.join(format!("cf_test_stem_v0_{pid}.wav"));
        let p_v1 = tmp.join(format!("cf_test_stem_v1_{pid}.wav"));
        let _cleanup = StemTestCleanup(p_v0.clone(), p_v1.clone());

        // V0 solo (`mute_mask = 0b110`) must carry real audio.
        let f0 = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0b110, 2, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(f0 > 0);
        wait_for_progressive_done(f0);
        export_current_wav(p_v0.to_str().unwrap()).expect("export v0 wav");

        // V1 solo (`mute_mask = 0b101`) must be completely silent (NOT full mix!).
        let f1 = load_sid_preview_chips_progressive_slices(
            1, &chip_is_6581, 1, sr, 0b101, 2, &row_times, &rows, &insts,
            &[], &[], &[], &[], &[], &[], &[], &[], false,
        );
        assert!(f1 > 0);
        wait_for_progressive_done(f1);
        export_current_wav(p_v1.to_str().unwrap()).expect("export v1 wav");

        let peak_v0 = read_max_abs(&p_v0);
        let peak_v1 = read_max_abs(&p_v1);
        drop(_cleanup);

        assert!(peak_v0 > 1000, "Expected audible V0 stem, got peak {peak_v0}");
        assert_eq!(peak_v1, 0, "Expected silent V1 stem when muted, got peak {peak_v1}");
    }

    #[test]
    fn compute_chip_scale_equalizes_max_bus_gain_across_sids_and_stereo_modes() {
        for stereo_mode in 0u8..=2u8 {
            for n_sids in 1usize..=3usize {
                let scale = compute_chip_scale(n_sids, stereo_mode);
                let (mut sum_l, mut sum_r) = (0.0_f32, 0.0_f32);
                for c in 0..n_sids {
                    let (gl, gr) = vice_chip_gains(c * 3, stereo_mode);
                    sum_l += gl * scale;
                    sum_r += gr * scale;
                }
                let max_bus = sum_l.max(sum_r);
                assert!(
                    (max_bus - BASE_1SID_SAFE_SCALE).abs() < 1e-5,
                    "n_sids={n_sids} mode={stereo_mode}: max_bus={max_bus} expected {BASE_1SID_SAFE_SCALE}"
                );
            }
        }
    }
}
