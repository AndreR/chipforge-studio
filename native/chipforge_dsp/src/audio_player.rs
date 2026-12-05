use crate::live_synth::LiveSidSynth;
use crate::sf2_synth::load_soundfont_cached;
use crate::sid_model::{FastGt2SidRenderer, FilterSpec, SidGenome};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use once_cell::sync::Lazy;
use rayon::prelude::*;
use realfft::RealFftPlanner;
use rustysynth::{Synthesizer, SynthesizerSettings};
use std::f32::consts::TAU;
use std::fs::File;
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicUsize, Ordering};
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

struct SharedAudioBuffer {
    samples: Arc<Vec<f32>>,
    voice_mono: Arc<Vec<Vec<i16>>>,
    total_frames: usize,
    sample_rate: u32,
}

struct PlayerControl {
    buffer: Mutex<SharedAudioBuffer>,
    frame_pos: AtomicUsize,
    loop_start: AtomicUsize,
    loop_end: AtomicUsize,
    buffer_gen: std::sync::atomic::AtomicU64,
    speed_pct: AtomicU32,
    is_playing: AtomicBool,
    stream_started: AtomicBool,
}

static PLAYER: Lazy<Arc<PlayerControl>> = Lazy::new(|| {
    Arc::new(PlayerControl {
        buffer: Mutex::new(SharedAudioBuffer {
            samples: Arc::new(Vec::new()),
            voice_mono: Arc::new(Vec::new()),
            total_frames: 0,
            sample_rate: 44100,
        }),
        frame_pos: AtomicUsize::new(0),
        loop_start: AtomicUsize::new(0),
        loop_end: AtomicUsize::new(0),
        buffer_gen: std::sync::atomic::AtomicU64::new(0),
        speed_pct: AtomicU32::new(100),
        is_playing: AtomicBool::new(false),
        stream_started: AtomicBool::new(false),
    })
});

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

pub fn live_note_off(pitch: i32) {
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NoteOff { pitch });
}

pub fn live_all_notes_off() {
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::AllNotesOff);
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
        let (retire_tx, retire_rx) = std::sync::mpsc::sync_channel::<Arc<Vec<f32>>>(16);
        let cmd_rx = CmdRxHolder(LIVE_CMD_CH.1.lock().ok().and_then(|mut g| g.take()));
        let mut live_synth = LiveSidSynth::new();
        live_synth.set_sample_rate(device_sr);

        let mut frac_cursor = 0.0_f64;
        let mut last_seen_frame = usize::MAX;
        let mut last_seen_gen = u64::MAX;
        let mut env_gain = 0.0_f32;
        let mut last_l = 0.0_f32;
        let mut last_r = 0.0_f32;
        let mut xfade_rem = 0_usize;
        let mut xfade_from_l = 0.0_f32;
        let mut xfade_from_r = 0.0_f32;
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
        let mut cached_samples: Arc<Vec<f32>> = Arc::new(Vec::new());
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
                        let new_samples = Arc::clone(&g.samples);
                        let old_samples = std::mem::replace(&mut cached_samples, new_samples);
                        let _ = retire_tx.try_send(old_samples);
                        cached_total_frames = g.total_frames;
                        cached_buf_sr = g.sample_rate.max(8000);
                        last_seen_gen = cur_gen;
                        let shared_pos = ctrl_cb.frame_pos.load(Ordering::Relaxed);
                        last_seen_frame = shared_pos;
                        frac_cursor = shared_pos as f64;
                        if env_gain > 0.05 {
                            xfade_rem = xfade_len;
                            xfade_from_l = last_l * env_gain;
                            xfade_from_r = last_r * env_gain;
                        } else {
                            xfade_rem = 0;
                        }
                        env_gain = 0.0;
                    }
                }

                // 3. Process output in bounded chunks (<= LIVE_CHUNK_FRAMES) so local_live never resizes
                let want_play = ctrl_cb.is_playing.load(Ordering::Relaxed);
                let has_song = want_play && cached_total_frames > 0 && !cached_samples.is_empty();

                if has_song {
                    let samples = &cached_samples;
                    let total_frames = cached_total_frames;
                    let buf_sr = cached_buf_sr;
                    let shared_pos = ctrl_cb.frame_pos.load(Ordering::Relaxed);
                    if shared_pos != last_seen_frame {
                        if last_seen_frame != usize::MAX && env_gain > 0.05 {
                            xfade_rem = xfade_len;
                            xfade_from_l = last_l;
                            xfade_from_r = last_r;
                        }
                        frac_cursor = shared_pos as f64;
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
                            let p0 = frac_cursor as usize;
                            if has_loop && p0 >= l_end {
                                if env_gain > 0.05 {
                                    xfade_rem = xfade_len;
                                    xfade_from_l = last_l;
                                    xfade_from_r = last_r;
                                }
                                frac_cursor = l_start as f64;
                            }
                            let idx0 = frac_cursor as usize;
                            let (song_l, song_r) = if idx0 < total_frames {
                                let idx1 = (idx0 + 1).min(total_frames - 1);
                                let t = (frac_cursor - idx0 as f64) as f32;
                                let l0 = samples.get(idx0 * 2).copied().unwrap_or(0.0);
                                let r0 = samples.get(idx0 * 2 + 1).copied().unwrap_or(l0);
                                let l1 = samples.get(idx1 * 2).copied().unwrap_or(l0);
                                let r1 = samples.get(idx1 * 2 + 1).copied().unwrap_or(r0);
                                let mut l = l0 + (l1 - l0) * t;
                                let mut r = r0 + (r1 - r0) * t;
                                if xfade_rem > 0 {
                                    let alpha = 1.0 - (xfade_rem as f32 / xfade_len as f32);
                                    l = xfade_from_l + (l - xfade_from_l) * alpha;
                                    r = xfade_from_r + (r - xfade_from_r) * alpha;
                                    xfade_rem -= 1;
                                }
                                env_gain = (env_gain + ramp_up).min(1.0);
                                last_l = l;
                                last_r = r;
                                frac_cursor += step;
                                (l * env_gain, r * env_gain)
                            } else {
                                env_gain = (env_gain - ramp_down).max(0.0);
                                if env_gain <= 1e-5 {
                                    last_l = 0.0;
                                    last_r = 0.0;
                                    ctrl_cb.is_playing.store(false, Ordering::Relaxed);
                                }
                                (last_l * env_gain, last_r * env_gain)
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
                    let next_pos = (frac_cursor as usize).min(total_frames);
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
                            let (song_l, song_r) = if env_gain > 1e-5 {
                                env_gain = (env_gain - ramp_down).max(0.0);
                                (last_l * env_gain, last_r * env_gain)
                            } else {
                                env_gain = 0.0;
                                last_l = 0.0;
                                last_r = 0.0;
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
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
    if let Ok(mut g) = PLAYER.buffer.lock() {
        g.samples = Arc::new(pcm_stereo);
        g.voice_mono = Arc::new(voice_mono);
        g.total_frames = total_frames;
        g.sample_rate = sample_rate;
    }
    PLAYER.buffer_gen.fetch_add(1, Ordering::Release);
    ensure_audio_thread_started();
    total_frames
}

pub fn play_audio() -> bool {
    ensure_audio_thread_started();
    let total = PLAYER.buffer.lock().map(|g| g.total_frames).unwrap_or(0);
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
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
}

pub fn seek_audio(frame: usize) {
    let total = PLAYER.buffer.lock().map(|g| g.total_frames).unwrap_or(0);
    PLAYER.frame_pos.store(frame.min(total), Ordering::SeqCst);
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
        .map(|g| (g.total_frames, g.sample_rate))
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
        let total = PLAYER.buffer.lock().map(|g| g.total_frames).unwrap_or(0);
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

    let (voice_mono, total) = match PLAYER.buffer.lock() {
        Ok(g) => (Arc::clone(&g.voice_mono), g.total_frames),
        Err(_) => return false,
    };
    if total == 0 || voice_idx >= voice_mono.len() {
        return false;
    }
    let buf = &voice_mono[voice_idx];
    if buf.is_empty() {
        // Per-voice capture is active, this voice simply has no notes (silent).
        return true;
    }

    let pos = PLAYER.frame_pos.load(Ordering::Relaxed).min(buf.len());
    if !PLAYER.is_playing.load(Ordering::Relaxed) && (pos == 0 || pos >= total) {
        return true;
    }
    // 4x stride gives a ~11.6 ms window for 128 display points @ 44.1 kHz (~0.8 cycles at 65 Hz,
    // ~5 cycles at 440 Hz), centered on the nearest rising zero-crossing to `pos` so pitch changes
    // stay visually locked to the center of the scope (matching the MP4 video generator).
    const STRIDE: usize = 4;
    let half_win = (out_scope.len() * STRIDE) / 2;
    let search_half = half_win.min(512);
    let mut center = pos;
    let max_idx = buf.len().saturating_sub(2);
    for d in 0..=search_half {
        if pos >= d {
            let f = pos - d;
            if f < max_idx && buf[f] <= 0 && buf[f + 1] > 0 {
                center = f;
                break;
            }
        }
        let f2 = pos + d;
        if d > 0 && f2 < max_idx && buf[f2] <= 0 && buf[f2 + 1] > 0 {
            center = f2;
            break;
        }
    }
    let start = center.saturating_sub(half_win);

    const INV_I16: f32 = 1.0 / 32767.0;
    for (i, dst) in out_scope.iter_mut().enumerate() {
        let f = start + i * STRIDE;
        if f < buf.len() {
            *dst = (buf[f] as f32 * INV_I16).clamp(-1.0, 1.0);
        }
    }
    true
}

/// Extracts a zero-crossing-aligned post-filter mono scope window for a SID chip (voices chip*3..chip*3+3).
pub fn get_chip_scope(chip_idx: usize, out_scope: &mut [f32]) -> bool {
    out_scope.fill(0.0);
    if out_scope.is_empty() || chip_idx >= MAX_SCOPE_VOICES / 3 {
        return false;
    }

    let (voice_mono, total) = match PLAYER.buffer.lock() {
        Ok(g) => (Arc::clone(&g.voice_mono), g.total_frames),
        Err(_) => return false,
    };
    let base_v = chip_idx * 3;
    if total == 0 || base_v >= voice_mono.len() {
        return false;
    }
    let mut active: [&[i16]; 3] = [&[], &[], &[]];
    let mut active_cnt = 0usize;
    let mut max_len = 0usize;
    for k in 0..3 {
        if base_v + k < voice_mono.len() && !voice_mono[base_v + k].is_empty() {
            active[active_cnt] = &voice_mono[base_v + k];
            max_len = max_len.max(active[active_cnt].len());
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
    const INV_I16: f32 = 1.0 / 32767.0;
    let chip_gain = 1.0 / (active_cnt as f32).sqrt();
    let sample_chip = |f: usize| -> f32 {
        let mut sum = 0.0_f32;
        for buf in active.iter().take(active_cnt) {
            if f < buf.len() {
                sum += buf[f] as f32 * INV_I16;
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

    let (samples, total, sr) = match PLAYER.buffer.lock() {
        Ok(g) => (Arc::clone(&g.samples), g.total_frames, g.sample_rate),
        Err(_) => return,
    };
    if total == 0 || samples.is_empty() {
        return;
    }

    let pos = frame_pos.min(total);
    let scope_len = out_scope.len();
    if scope_len > 0 {
        const STRIDE: usize = 4;
        let half_win = (scope_len * STRIDE) / 2;
        let search_half = half_win.min(512);
        let sample_mono = |f: usize| -> f32 {
            let idx = f * 2;
            let l = samples.get(idx).copied().unwrap_or(0.0);
            let r = samples.get(idx + 1).copied().unwrap_or(l);
            0.65 * (l + r)
        };
        let mut center = pos;
        let max_idx = total.saturating_sub(2);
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
            if f < total {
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
            if f < total {
                let idx = f * 2;
                let l = samples.get(idx).copied().unwrap_or(0.0);
                let r = samples.get(idx + 1).copied().unwrap_or(l);
                let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
                *dst = 0.65 * (l + r) * win;
            }
        }
        compute_log_spectrum_bins(&mut input, sr, out_bins);
    }
}

/// Exports the currently loaded stereo PCM buffer as a 16-bit PCM WAV file.
pub fn export_current_wav(path: &str) -> Result<(), String> {
    let (samples, total_frames, sr) = PLAYER
        .buffer
        .lock()
        .map(|g| (Arc::clone(&g.samples), g.total_frames, g.sample_rate))
        .map_err(|_| "Audio buffer mutex poisoned".to_string())?;
    if total_frames == 0 || samples.is_empty() {
        return Err("No audio buffer loaded to export.".to_string());
    }

    let data_bytes = (total_frames * 2 * 2) as u32;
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

    let mut raw = Vec::with_capacity(total_frames * 4);
    for i in 0..(total_frames * 2) {
        let s = samples.get(i).copied().unwrap_or(0.0).clamp(-1.0, 1.0);
        let q = (s * 32767.0).round() as i16;
        raw.extend_from_slice(&q.to_le_bytes());
    }
    file.write_all(&raw).map_err(|e| e.to_string())?;
    Ok(())
}
