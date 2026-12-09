use crate::live_synth::LiveSidSynth;
use crate::sf2_synth::load_soundfont_cached;
use crate::sid_model::{FastGt2SidRenderer, FilterSpec, SidGenome, StatefulSidChip};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use once_cell::sync::Lazy;
use rayon::prelude::*;
use realfft::RealFftPlanner;
use rustysynth::{Synthesizer, SynthesizerSettings};
use std::f32::consts::TAU;
use std::fs::File;
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicI16, AtomicU32, AtomicU64, AtomicU8, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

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

#[derive(Clone, Copy, PartialEq, Eq)]
enum MidiEvKind {
    NoteOff = 0,
    NoteOn = 1,
}

#[derive(Clone, Copy)]
struct ScheduledMidiEv {
    sample_idx: usize,
    kind: MidiEvKind,
    channel: i32,
    pitch: i32,
    vel: i32,
    prog: i32,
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

/// Renders a list of `MidiPreviewNote` into interleaved stereo PCM (`f32`, 2 channels).
pub fn render_midi_preview_pcm(
    sf2_path: Option<&str>,
    notes: &[MidiPreviewNote],
    sample_rate: u32,
) -> Vec<f32> {
    let sr = sample_rate.max(22050);
    if notes.is_empty() {
        return Vec::new();
    }

    let max_end_sec = notes
        .iter()
        .map(|n| {
            let st = sanitize_sec(n.start_sec, 0.0, MAX_PREVIEW_SEC);
            let dur = sanitize_sec(n.dur_sec, 0.04, MAX_PREVIEW_SEC);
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
            if let Ok(mut synth) = Synthesizer::new(&sf2, &settings) {
                let mut events = Vec::with_capacity(notes.len() * 2);
                for n in notes {
                    let st = sanitize_sec(n.start_sec, 0.0, MAX_PREVIEW_SEC);
                    let dur = sanitize_sec(n.dur_sec, 0.03, MAX_PREVIEW_SEC);
                    let s_on = ((st * sr as f64).round() as usize).min(total_frames.saturating_sub(1));
                    let s_off = (((st + dur).min(MAX_PREVIEW_SEC) * sr as f64).round() as usize)
                        .min(total_frames);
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
                events.sort_by_key(|e| (e.sample_idx, e.kind as u8));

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
                normalize_stereo_peak(&mut pcm, 0.90);
                return pcm;
            }
        }
    }

    // Fallback polyphonic synth if no SoundFont is loaded
    let mut pcm = vec![0.0_f32; total_samples];
    for n in notes {
        let st = sanitize_sec(n.start_sec, 0.0, MAX_PREVIEW_SEC);
        let dur = sanitize_sec(n.dur_sec, 0.04, MAX_PREVIEW_SEC);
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
    normalize_stereo_peak(&mut pcm, 0.88);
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

#[inline]
fn vice_chip_gains(voice_idx: usize, stereo_mode: u8) -> (f32, f32) {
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

struct ProgressiveAudioBuffer {
    samples: Vec<AtomicU32>,
    voice_mono: Vec<Vec<AtomicI16>>,
    voice_ctrl: Vec<Vec<AtomicU8>>,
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
        is_playing: AtomicBool::new(false),
        stream_started: AtomicBool::new(false),
    })
});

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
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
    },
    NotesOn {
        notes: [SidPreviewNote; 6],
        count: usize,
        key_pitch: i32,
        is_6581: bool,
        multispeed: i32,
        auto_release_sec: f32,
    },
    NoteOff {
        pitch: i32,
    },
    AllNotesOff,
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

pub fn live_note_on(note: &SidPreviewNote, is_6581: bool, multispeed: i32, auto_release_sec: f32) {
    ensure_audio_thread_started();
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NoteOn {
        note: *note,
        is_6581,
        multispeed,
        auto_release_sec,
    });
}

pub fn live_notes_on(notes: &[SidPreviewNote], key_pitch: i32, is_6581: bool, multispeed: i32, auto_release_sec: f32) {
    if notes.is_empty() {
        return;
    }
    ensure_audio_thread_started();
    let count = notes.len().min(6);
    let mut buf = [notes[0]; 6];
    buf[..count].copy_from_slice(&notes[..count]);
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NotesOn {
        notes: buf,
        count,
        key_pitch,
        is_6581,
        multispeed,
        auto_release_sec,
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
            let (l0, r0) = data.sample_lr(idx0);
            let (l1, r1) = data.sample_lr(idx1);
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
                        match cmd {
                            LiveSynthCmd::NoteOn {
                                note,
                                is_6581,
                                multispeed,
                                auto_release_sec,
                            } => {
                                live_synth.note_on(&note, is_6581, multispeed, auto_release_sec);
                            }
                            LiveSynthCmd::NotesOn {
                                notes,
                                count,
                                key_pitch,
                                is_6581,
                                multispeed,
                                auto_release_sec,
                            } => {
                                let n = count.min(notes.len());
                                live_synth.notes_on(&notes[..n], key_pitch, is_6581, multispeed, auto_release_sec);
                            }
                            LiveSynthCmd::NoteOff { pitch } => {
                                live_synth.note_off(pitch);
                            }
                            LiveSynthCmd::AllNotesOff => {
                                live_synth.all_notes_off();
                            }
                        }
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
        for f in 0..fade_in {
            let t = f as f32 / fade_in.max(1) as f32;
            let g = 0.5 - 0.5 * (std::f32::consts::PI * t).cos();
            pcm_stereo[f * 2] *= g;
            pcm_stereo[f * 2 + 1] *= g;
        }
        let fade_out = ((sample_rate as f32 * 0.020) as usize).min(total_frames / 4);
        for k in 0..fade_out {
            let idx = total_frames - 1 - k;
            let t = k as f32 / fade_out.max(1) as f32;
            let g = 0.5 - 0.5 * (std::f32::consts::PI * t).cos();
            pcm_stereo[idx * 2] *= g;
            pcm_stereo[idx * 2 + 1] *= g;
        }
    }
    PLAYER.is_playing.store(false, Ordering::SeqCst);
    PLAYER.load_epoch.fetch_add(1, Ordering::SeqCst);
    cancel_and_join_render_job();
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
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

struct SidChunkRenderState {
    planned: Vec<PlannedSidNote>,
    next_note_idx: usize,
    active: Vec<ActiveSidNote>,
    sr: u32,
    is_6581: bool,
    multispeed: i32,
    stereo_mode: u8,
    total_frames: usize,
    fade_in: usize,
    fade_out: usize,
    dc_x1_l: f32,
    dc_y1_l: f32,
    dc_x1_r: f32,
    dc_y1_r: f32,
    v_dc_x1: [f32; MAX_SCOPE_VOICES],
    v_dc_y1: [f32; MAX_SCOPE_VOICES],
    used_voices: [bool; MAX_SCOPE_VOICES],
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
                    let actual_end = pn.start_frame.saturating_add(wav.len()).min(self.total_frames);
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
        let mut chunk_voice: [Vec<f32>; MAX_SCOPE_VOICES] = std::array::from_fn(|v| {
            if self.used_voices[v] {
                vec![0.0_f32; len]
            } else {
                Vec::new()
            }
        });

        for an in &self.active {
            let ov_start = an.start_frame.max(chunk_start);
            let ov_end = an.end_frame.min(chunk_end);
            if ov_start >= ov_end {
                continue;
            }
            let (gl, gr) = vice_chip_gains(an.voice_idx, self.stereo_mode);
            let has_v = an.voice_idx < MAX_SCOPE_VOICES && self.used_voices[an.voice_idx];
            for f in ov_start..ov_end {
                let s = an.wav[f - an.start_frame];
                let local = f - chunk_start;
                let scaled = s * 0.45;
                chunk_pcm[local * 2] += scaled * gl;
                chunk_pcm[local * 2 + 1] += scaled * gr;
                if has_v {
                    chunk_voice[an.voice_idx][local] += s;
                }
            }
        }

        self.active.retain(|an| an.end_frame > chunk_end);

        const R_DC: f32 = 0.9985;
        let fade_out_start = self.total_frames.saturating_sub(self.fade_out);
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

            if global_f < self.fade_in && self.fade_in > 0 {
                let t = global_f as f32 / self.fade_in as f32;
                let g = 0.5 - 0.5 * (std::f32::consts::PI * t).cos();
                yl *= g;
                yr *= g;
            }
            if global_f >= fade_out_start && self.fade_out > 0 {
                let k = self.total_frames - 1 - global_f;
                let t = k as f32 / self.fade_out as f32;
                let g = 0.5 - 0.5 * (std::f32::consts::PI * t).cos();
                yl *= g;
                yr *= g;
            }

            buf.samples[global_f * 2].store(yl.clamp(-1.0, 1.0).to_bits(), Ordering::Relaxed);
            buf.samples[global_f * 2 + 1].store(yr.clamp(-1.0, 1.0).to_bits(), Ordering::Relaxed);
        }

        for v in 0..MAX_SCOPE_VOICES {
            if !self.used_voices[v] || buf.voice_mono[v].is_empty() {
                continue;
            }
            let mut x1 = self.v_dc_x1[v];
            let mut y1 = self.v_dc_y1[v];
            let src = &chunk_voice[v];
            let dst = &buf.voice_mono[v];
            for local in 0..len {
                let x = src[local];
                let y = x - x1 + R_DC * y1;
                x1 = x;
                y1 = y;
                let q = (y.clamp(-1.0, 1.0) * 32767.0).round() as i16;
                dst[chunk_start + local].store(q, Ordering::Relaxed);
            }
            self.v_dc_x1[v] = x1;
            self.v_dc_y1[v] = y1;
        }

        if cancel.load(Ordering::Acquire) {
            return false;
        }
        buf.buffered_frames.store(chunk_end, Ordering::Release);
        true
    }
}

struct RenderDoneGuard(Arc<ProgressiveAudioBuffer>);

impl Drop for RenderDoneGuard {
    fn drop(&mut self) {
        self.0.render_done.store(true, Ordering::Release);
    }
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

    PLAYER.is_playing.store(false, Ordering::SeqCst);
    let my_epoch = PLAYER.load_epoch.fetch_add(1, Ordering::SeqCst) + 1;
    cancel_and_join_render_job();
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);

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

    let Some(total_samples) = total_frames.checked_mul(2) else {
        return load_pcm_buffer(Vec::new(), sr);
    };

    planned.sort_by_key(|p| p.start_frame);

    let mut samples = Vec::with_capacity(total_samples);
    samples.resize_with(total_samples, || AtomicU32::new(0));

    let voice_mono: Vec<Vec<AtomicI16>> = (0..MAX_SCOPE_VOICES)
        .map(|v| {
            if used_voices[v] {
                let mut vec = Vec::with_capacity(total_frames);
                vec.resize_with(total_frames, || AtomicI16::new(0));
                vec
            } else {
                Vec::new()
            }
        })
        .collect();

    let prog_buf = Arc::new(ProgressiveAudioBuffer {
        samples,
        voice_mono,
        voice_ctrl: Vec::new(),
        buffered_frames: AtomicUsize::new(0),
        render_done: AtomicBool::new(false),
        total_frames,
        sample_rate: sr,
    });

    let fade_in = ((sr as f32 * 0.012) as usize).min(total_frames / 4);
    let fade_out = ((sr as f32 * 0.020) as usize).min(total_frames / 4);
    let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);

    let mut state = SidChunkRenderState {
        planned,
        next_note_idx: 0,
        active: Vec::new(),
        sr,
        is_6581,
        multispeed,
        stereo_mode,
        total_frames,
        fade_in,
        fade_out,
        dc_x1_l: 0.0,
        dc_y1_l: 0.0,
        dc_x1_r: 0.0,
        dc_y1_r: 0.0,
        v_dc_x1: [0.0; MAX_SCOPE_VOICES],
        v_dc_y1: [0.0; MAX_SCOPE_VOICES],
        used_voices,
    };

    let chunk_frames = (sr as usize) * PROGRESSIVE_CHUNK_SECONDS;
    let initial_end = chunk_frames.min(total_frames);
    let no_cancel = AtomicBool::new(false);
    let _ = state.render_chunk(&prog_buf, 0, initial_end, &no_cancel);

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
                    if !state.render_chunk(&buf_bg, cur, next, &cancel_bg) {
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
    get_scope_and_spectrum_at(pos, out_scope, out_bins);
}

/// Extracts a rising-zero-crossing triggered oscilloscope window for a single SID voice
/// from the real rendered per-voice PCM buffer. Returns `true` if real per-voice data is available.
pub fn get_voice_scope(voice_idx: usize, out_scope: &mut [f32]) -> bool {
    out_scope.fill(0.0);
    if out_scope.is_empty() || voice_idx >= MAX_SCOPE_VOICES {
        return false;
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
    let pos = PLAYER.frame_pos.load(Ordering::Relaxed).min(buf_len);
    if !PLAYER.is_playing.load(Ordering::Relaxed) && (pos == 0 || pos >= total) {
        return true;
    }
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
    let pos = PLAYER.frame_pos.load(Ordering::Relaxed).min(avail.saturating_sub(1));
    if !PLAYER.is_playing.load(Ordering::Relaxed) && (pos == 0 || pos >= p.total_frames.saturating_sub(1)) {
        return 0;
    }
    let blk = (pos / CTRL_STRIDE).min(ctrls.len().saturating_sub(1));
    ctrls[blk].load(Ordering::Relaxed) as i32
}

/// Extracts a zero-crossing-aligned post-filter mono scope window for a SID chip (voices chip*3..chip*3+3).
pub fn get_chip_scope(chip_idx: usize, out_scope: &mut [f32]) -> bool {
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
    let mut active_voices = [0usize; 3];
    let mut active_lens = [0usize; 3];
    let mut active_cnt = 0usize;
    let mut max_len = 0usize;
    for k in 0..3 {
        let v_idx = base_v + k;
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

    let pos = PLAYER.frame_pos.load(Ordering::Relaxed).min(max_len);
    if !PLAYER.is_playing.load(Ordering::Relaxed) && (pos == 0 || pos >= total) {
        return true;
    }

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

    let pos = frame_pos.min(avail);
    let scope_len = out_scope.len();
    if scope_len > 0 {
        const STRIDE: usize = 4;
        let half_win = (scope_len * STRIDE) / 2;
        let search_half = half_win.min(512);
        let sample_mono = |f: usize| -> f32 {
            let (l, r) = data.sample_lr(f);
            0.65 * (l + r)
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
                *dst = (sample_mono(f) * 1.65).clamp(-1.0, 1.0);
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
                let (l, r) = data.sample_lr(f);
                let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
                *dst = 0.65 * (l + r) * win;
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

    let mut raw = Vec::with_capacity(export_frames * 4);
    for f in 0..export_frames {
        let (l, r) = data.sample_lr(f);
        let ql = (l.clamp(-1.0, 1.0) * 32767.0).round() as i16;
        let qr = (r.clamp(-1.0, 1.0) * 32767.0).round() as i16;
        raw.extend_from_slice(&ql.to_le_bytes());
        raw.extend_from_slice(&qr.to_le_bytes());
    }
    file.write_all(&raw).map_err(|e| e.to_string())?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    static AUDIO_TEST_LOCK: Lazy<Mutex<()>> = Lazy::new(|| Mutex::new(()));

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
            voice_ctrl: Vec::new(),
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
            );
            if end {
                ended = true;
                break;
            }
        }
        assert!(ended, "reaching end of finished buffer must signal end");
    }

    #[test]
    fn silent_or_muted_modulator_exposes_oscillator_scope() {
        // Direct StatefulSidChip HW-modulator tap test: V0 silent/muted while V1 uses TRI+RM (0x15)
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
    }
}
