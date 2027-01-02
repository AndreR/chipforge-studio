use crate::live_synth::{LiveSidSynth, SidSynthPatch};
use crate::sf2_synth::load_soundfont_cached;
use crate::sid_model::{FilterSpec, SidGenome};
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use rustysynth::{Synthesizer, SynthesizerSettings};
use std::f32::consts::TAU;
use std::fs::File;
use std::io::Write;
use std::sync::atomic::{AtomicBool, AtomicI16, AtomicU16, AtomicU32, AtomicU64, AtomicU8, AtomicUsize, Ordering};
use std::sync::{Arc, LazyLock, Mutex};

pub use chipforge_sid_core::gt2_tables::NTSC_FPS;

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

/// Steps a `rustysynth::Synthesizer` through pre-scheduled MIDI events in `<= 512`-sample blocks,
/// invoking `on_block(start_frame, left, right)` for each rendered stereo block.
pub(crate) fn render_midi_events_to_stereo(
    synth: &mut Synthesizer,
    events: &[ScheduledMidiEv],
    total_frames: usize,
    mut on_block: impl FnMut(usize, &[f32], &[f32]),
) {
    const BLOCK_SIZE: usize = 512;
    let mut last_prog = [-1_i32; 16];
    let mut left = [0.0_f32; BLOCK_SIZE];
    let mut right = [0.0_f32; BLOCK_SIZE];
    let mut ev_idx = 0usize;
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
                    synth.process_midi_message(
                        ev.channel,
                        0xE0,
                        ev.vel & 0x7F,
                        (ev.vel >> 7) & 0x7F,
                    );
                }
            }
            ev_idx += 1;
        }

        let next_ev = if ev_idx < events.len() {
            events[ev_idx].sample_idx.min(total_frames)
        } else {
            total_frames
        };
        let step = next_ev
            .saturating_sub(cur_frame)
            .clamp(1, BLOCK_SIZE)
            .min(total_frames - cur_frame);
        synth.render(&mut left[..step], &mut right[..step]);
        on_block(cur_frame, &left[..step], &right[..step]);
        cur_frame += step;
    }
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
                let mut pcm = vec![0.0_f32; total_samples];
                render_midi_events_to_stereo(&mut synth, &events, total_frames, |start, l, r| {
                    for i in 0..l.len() {
                        let dst = (start + i) * 2;
                        pcm[dst] = l[i];
                        pcm[dst + 1] = r[i];
                    }
                });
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

pub const MAX_SCOPE_VOICES: usize = 9;

/// 0 = Mono, 1 = VICE Hardware Stereo (100/0, 0/100, 100/100), 2 = Headphone Crossfeed (85/25, 25/85, 80/80).
pub(crate) static VICE_STEREO_MODE: std::sync::atomic::AtomicU8 =
    std::sync::atomic::AtomicU8::new(0);

pub fn set_vice_stereo_mode(mode: u8) {
    VICE_STEREO_MODE.store(mode, Ordering::SeqCst);
}

#[cfg(test)]
pub(crate) use chipforge_sid_core::sng_types::BASE_1SID_SAFE_SCALE;
pub(crate) use chipforge_sid_core::sng_types::{compute_chip_scale, vice_chip_gains};

fn normalize_stereo_peak(pcm: &mut [f32], target_peak: f32) {
    let peak = pcm.iter().map(|v| v.abs()).fold(0.0_f32, f32::max);
    if peak > target_peak && peak > 1e-6 {
        let gain = target_peak / peak;
        for v in pcm.iter_mut() {
            *v *= gain;
        }
    }
}

pub(super) const CTRL_STRIDE: usize = 128;
pub(super) const MAX_SID_CHIPS: usize = MAX_SCOPE_VOICES / 3;

pub(crate) struct ProgressiveAudioBuffer {
    pub(super) samples: Vec<AtomicU32>,
    pub(super) voice_mono: Vec<Vec<AtomicI16>>,
    pub(super) voice_mix_mono: Vec<Vec<AtomicI16>>,
    pub(super) voice_ctrl: Vec<Vec<AtomicU8>>,
    pub(super) chip_regs: Vec<Vec<[AtomicU8; 25]>>,
    pub(super) buffered_frames: AtomicUsize,
    pub(super) render_done: AtomicBool,
    pub(super) total_frames: usize,
    pub(super) sample_rate: u32,
}

#[derive(Clone)]
pub(super) enum AudioData {
    Static {
        samples: Arc<Vec<f32>>,
        voice_mono: Arc<Vec<Vec<i16>>>,
        total_frames: usize,
        sample_rate: u32,
    },
    Progressive(Arc<ProgressiveAudioBuffer>),
}

impl AudioData {
    pub(super) fn empty() -> Self {
        Self::Static {
            samples: Arc::new(Vec::new()),
            voice_mono: Arc::new(Vec::new()),
            total_frames: 0,
            sample_rate: 44100,
        }
    }

    #[inline]
    pub(super) fn total_frames(&self) -> usize {
        match self {
            Self::Static { total_frames, .. } => *total_frames,
            Self::Progressive(p) => p.total_frames,
        }
    }

    #[inline]
    pub(super) fn sample_rate(&self) -> u32 {
        match self {
            Self::Static { sample_rate, .. } => *sample_rate,
            Self::Progressive(p) => p.sample_rate,
        }
    }

    #[inline]
    pub(super) fn buffered_frames(&self) -> usize {
        match self {
            Self::Static { total_frames, .. } => *total_frames,
            Self::Progressive(p) => p.buffered_frames.load(Ordering::Acquire).min(p.total_frames),
        }
    }

    #[inline]
    pub(super) fn is_render_done(&self) -> bool {
        match self {
            Self::Static { .. } => true,
            Self::Progressive(p) => p.render_done.load(Ordering::Acquire),
        }
    }

    #[inline]
    pub(super) fn is_empty(&self) -> bool {
        match self {
            Self::Static { samples, .. } => samples.is_empty(),
            Self::Progressive(p) => p.samples.is_empty(),
        }
    }

    #[inline]
    pub(super) fn sample_lr(&self, frame_idx: usize) -> (f32, f32) {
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
    pub(super) fn sample_lr_with_mute(&self, frame_idx: usize, mute_mask: u16, stereo_mode: u8) -> (f32, f32) {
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
                for (v, voice_buf) in p.voice_mix_mono.iter().take(max_v).enumerate() {
                    if (mute_mask & (1 << v)) == 0 && !voice_buf.is_empty() {
                        let s = voice_buf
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
                let n_sids = active_voices.clamp(1, MAX_SCOPE_VOICES).div_ceil(3);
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
    pub(super) fn voice_count(&self) -> usize {
        match self {
            Self::Static { voice_mono, .. } => voice_mono.len(),
            Self::Progressive(p) => p.voice_mono.len(),
        }
    }

    #[inline]
    pub(super) fn voice_is_empty(&self, voice_idx: usize) -> bool {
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
    pub(super) fn voice_len(&self, voice_idx: usize, avail_frames: usize) -> usize {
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
    pub(super) fn voice_sample_f32(&self, voice_idx: usize, frame_idx: usize) -> f32 {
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
    pub(super) fn voice_mix_sample_f32(&self, voice_idx: usize, frame_idx: usize) -> f32 {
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
}

pub(super) struct RenderJob {
    cancel: Arc<AtomicBool>,
    handle: Option<std::thread::JoinHandle<()>>,
}

pub(super) struct SharedAudioBuffer {
    pub(super) data: AudioData,
}

pub(super) struct PlayerControl {
    pub(super) buffer: Mutex<SharedAudioBuffer>,
    pub(super) render_job: Mutex<Option<RenderJob>>,
    load_epoch: AtomicU64,
    pub(super) frame_pos: AtomicUsize,
    loop_start: AtomicUsize,
    loop_end: AtomicUsize,
    pub(super) buffer_gen: AtomicU64,
    speed_pct: AtomicU32,
    output_gain_bits: AtomicU32,
    pub(super) live_voice_mute_mask: AtomicU16,
    pub(super) is_playing: AtomicBool,
    pub(super) stream_started: AtomicBool,
}

pub(super) static PLAYER: LazyLock<Arc<PlayerControl>> = LazyLock::new(|| {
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
        output_gain_bits: AtomicU32::new(1.0f32.to_bits()),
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

pub(super) const LIVE_RING_LEN: usize = 2048;
const LIVE_CHUNK_FRAMES: usize = 2048;
const LIVE_CMD_CAP: usize = 256;

pub(super) struct LiveRing {
    pub(super) buf: [f32; LIVE_RING_LEN],
    pub(super) write_pos: usize,
    pub(super) sample_rate: u32,
    pub(super) active: bool,
}

pub(super) struct LiveNotesOnCmd {
    pub(super) notes: [SidPreviewNote; 6],
    pub(super) inst_ids: [u16; 6],
    pub(super) count: usize,
    pub(super) key_pitch: i32,
    pub(super) velocity: f32,
    pub(super) is_6581: bool,
    pub(super) multispeed: i32,
    pub(super) auto_release_sec: f32,
}

pub(super) enum LiveSynthCmd {
    NotesOn(Box<LiveNotesOnCmd>),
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

pub(super) fn apply_live_synth_cmd(live_synth: &mut LiveSidSynth, cmd: LiveSynthCmd) {
    match cmd {
        LiveSynthCmd::NotesOn(cmd) => {
            let n = cmd.count.min(cmd.notes.len());
            live_synth.notes_on(
                &cmd.notes[..n],
                &cmd.inst_ids[..n],
                crate::live_synth::LiveNotesOnConfig {
                    key_pitch: cmd.key_pitch,
                    velocity: cmd.velocity,
                    is_6581: cmd.is_6581,
                    multispeed: cmd.multispeed,
                    auto_release_sec: cmd.auto_release_sec,
                },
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

type LiveCmdChannel = (
    std::sync::mpsc::SyncSender<LiveSynthCmd>,
    Mutex<Option<std::sync::mpsc::Receiver<LiveSynthCmd>>>,
);

static LIVE_CMD_CH: LazyLock<LiveCmdChannel> = LazyLock::new(|| {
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

pub(super) static LIVE_RING: LazyLock<Mutex<LiveRing>> = LazyLock::new(|| {
    Mutex::new(LiveRing {
        buf: [0.0; LIVE_RING_LEN],
        write_pos: 0,
        sample_rate: 44100,
        active: false,
    })
});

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
    let _ = LIVE_CMD_CH.0.try_send(LiveSynthCmd::NotesOn(Box::new(LiveNotesOnCmd {
        notes: buf,
        inst_ids: id_buf,
        count,
        key_pitch,
        velocity,
        is_6581,
        multispeed,
        auto_release_sec,
    })));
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

pub(super) struct SongCursorState {
    pub(super) frac_cursor: f64,
    env_gain: f32,
    smoothed_gain: f32,
    last_l: f32,
    last_r: f32,
    xfade_rem: usize,
    xfade_from_l: f32,
    xfade_from_r: f32,
}

impl SongCursorState {
    pub(super) fn new() -> Self {
        Self {
            frac_cursor: 0.0,
            env_gain: 0.0,
            smoothed_gain: get_audio_gain_linear(),
            last_l: 0.0,
            last_r: 0.0,
            xfade_rem: 0,
            xfade_from_l: 0.0,
            xfade_from_r: 0.0,
        }
    }

    #[allow(clippy::too_many_arguments)]
    #[inline]
    pub(super) fn step_frame(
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
            let target_gain = get_audio_gain_linear();
            self.smoothed_gain += (target_gain - self.smoothed_gain) * 0.002;
            let total_gain = self.env_gain * self.smoothed_gain;
            self.last_l = (l * self.smoothed_gain).clamp(-1.0, 1.0);
            self.last_r = (r * self.smoothed_gain).clamp(-1.0, 1.0);
            self.frac_cursor += step;
            ((l * total_gain).clamp(-1.0, 1.0), (r * total_gain).clamp(-1.0, 1.0), false)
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

#[allow(clippy::too_many_arguments)]
#[inline]
fn mix_output_chunks_with_live(
    data: &mut [f32],
    out_ch: usize,
    device_sr: u32,
    live_active: bool,
    live_synth: &mut LiveSidSynth,
    local_live: &mut [f32; LIVE_CHUNK_FRAMES],
    dc_x1_l: &mut f32,
    dc_y1_l: &mut f32,
    dc_x1_r: &mut f32,
    dc_y1_r: &mut f32,
    r_dc: f32,
    mut next_song_sample: impl FnMut() -> (f32, f32),
) {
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
            let (song_l, song_r) = next_song_sample();
            let live = local_live[fi];
            let xl = song_l + live;
            let xr = song_r + live;
            let yl = xl - *dc_x1_l + r_dc * *dc_y1_l;
            *dc_x1_l = xl;
            *dc_y1_l = yl;
            let yr = xr - *dc_x1_r + r_dc * *dc_y1_r;
            *dc_x1_r = xr;
            *dc_y1_r = yr;

            frame[0] = yl.clamp(-1.0, 1.0);
            if out_ch > 1 {
                frame[1] = yr.clamp(-1.0, 1.0);
            }
            for ch in &mut frame[2..out_ch] {
                *ch = 0.0;
            }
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
                    let mute_mask = ctrl_cb.live_voice_mute_mask.load(Ordering::Relaxed);
                    let stereo_mode = VICE_STEREO_MODE.load(Ordering::Relaxed);

                    mix_output_chunks_with_live(
                        data,
                        out_ch,
                        device_sr,
                        live_active,
                        &mut live_synth,
                        &mut local_live,
                        &mut dc_x1_l,
                        &mut dc_y1_l,
                        &mut dc_x1_r,
                        &mut dc_y1_r,
                        r_dc,
                        || {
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
                            (song_l, song_r)
                        },
                    );
                    let next_pos = (cursor.frac_cursor as usize).min(avail_frames);
                    last_seen_frame = next_pos;
                    ctrl_cb.frame_pos.store(next_pos, Ordering::Relaxed);
                } else {
                    // Never clear is_playing if a brand-new buffer hasn't been picked up yet!
                    if want_play && cur_gen == last_seen_gen && cached_total_frames == 0 {
                        ctrl_cb.is_playing.store(false, Ordering::Relaxed);
                    }
                    mix_output_chunks_with_live(
                        data,
                        out_ch,
                        device_sr,
                        live_active,
                        &mut live_synth,
                        &mut local_live,
                        &mut dc_x1_l,
                        &mut dc_y1_l,
                        &mut dc_x1_r,
                        &mut dc_y1_r,
                        r_dc,
                        || {
                            if cursor.env_gain > 1e-5 {
                                cursor.env_gain = (cursor.env_gain - ramp_down).max(0.0);
                                (cursor.last_l * cursor.env_gain, cursor.last_r * cursor.env_gain)
                            } else {
                                cursor.env_gain = 0.0;
                                cursor.last_l = 0.0;
                                cursor.last_r = 0.0;
                                (0.0, 0.0)
                            }
                        },
                    );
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
    reset_transport_and_cancel_render(false);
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

pub(super) const PROGRESSIVE_CHUNK_SECONDS: usize = 2;

pub(super) struct ProgressiveOutputState {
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
    pub(super) used_voices: [bool; MAX_SCOPE_VOICES],
}

impl ProgressiveOutputState {
    pub(super) fn new(sr: u32, total_frames: usize, used_voices: [bool; MAX_SCOPE_VOICES]) -> Self {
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

    pub(super) fn alloc_voice_chunk(&self, len: usize) -> [Vec<f32>; MAX_SCOPE_VOICES] {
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
    pub(super) fn finalize_chunk(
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

#[inline]
pub(super) fn soft_limit_sample(x: f32) -> f32 {
    let ax = x.abs();
    if ax <= 0.90 {
        x
    } else {
        let over = (ax - 0.90) / 0.10;
        let shaped = 0.90 + 0.10 * over.tanh();
        x.signum() * shaped
    }
}

struct RenderDoneGuard(Arc<ProgressiveAudioBuffer>);

impl Drop for RenderDoneGuard {
    fn drop(&mut self) {
        self.0.render_done.store(true, Ordering::Release);
    }
}

/// Cancels any active background render job, resets transport/loop/mute state, and advances `load_epoch`.
/// When `clear_incomplete_buffer` is true and the current buffer was cancelled before rendering all frames,
/// the partial buffer is replaced with `AudioData::empty()` so callers never mistake a truncated fragment for a complete song.
fn reset_transport_and_cancel_render(clear_incomplete_buffer: bool) -> u64 {
    PLAYER.is_playing.store(false, Ordering::SeqCst);
    let next_epoch = PLAYER.load_epoch.fetch_add(1, Ordering::SeqCst) + 1;
    cancel_and_join_render_job();
    if clear_incomplete_buffer {
        if let Ok(mut g) = PLAYER.buffer.lock() {
            if g.data.total_frames() > 0 && g.data.buffered_frames() < g.data.total_frames() {
                g.data = AudioData::empty();
                PLAYER.buffer_gen.fetch_add(1, Ordering::Release);
            }
        }
    }
    PLAYER.frame_pos.store(0, Ordering::SeqCst);
    PLAYER.loop_start.store(0, Ordering::SeqCst);
    PLAYER.loop_end.store(0, Ordering::SeqCst);
    PLAYER.live_voice_mute_mask.store(0, Ordering::Relaxed);
    next_epoch
}

pub(super) fn begin_progressive_player_session() -> u64 {
    reset_transport_and_cancel_render(true)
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

pub(super) fn alloc_progressive_buffer(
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

pub(super) fn launch_progressive_render<F>(
    sr: u32,
    total_frames: usize,
    my_epoch: u64,
    prog_buf: Arc<ProgressiveAudioBuffer>,
    mut render_chunk: F,
) -> usize
where
    F: FnMut(&ProgressiveAudioBuffer, usize, usize, &AtomicBool) -> bool + Send + 'static,
{
    if PLAYER.load_epoch.load(Ordering::SeqCst) != my_epoch {
        prog_buf.render_done.store(true, Ordering::Release);
        return 0;
    }

    let chunk_frames = (sr as usize) * PROGRESSIVE_CHUNK_SECONDS;
    let initial_end = chunk_frames.min(total_frames);
    let no_cancel = AtomicBool::new(false);
    let _ = render_chunk(&prog_buf, 0, initial_end, &no_cancel);

    if initial_end >= total_frames {
        prog_buf.render_done.store(true, Ordering::Release);
    }

    let mut installed = false;
    if let Ok(mut g) = PLAYER.buffer.lock() {
        if PLAYER.load_epoch.load(Ordering::SeqCst) == my_epoch {
            g.data = AudioData::Progressive(Arc::clone(&prog_buf));
            PLAYER.buffer_gen.fetch_add(1, Ordering::Release);
            installed = true;
        }
    }
    if !installed {
        prog_buf.render_done.store(true, Ordering::Release);
        return 0;
    }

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
            let mut cancelled_before_register = false;
            if let Ok(mut job_guard) = PLAYER.render_job.lock() {
                if PLAYER.load_epoch.load(Ordering::SeqCst) == my_epoch {
                    *job_guard = Some(RenderJob {
                        cancel: Arc::clone(&cancel),
                        handle: Some(handle),
                    });
                } else {
                    cancel.store(true, Ordering::SeqCst);
                    drop(job_guard);
                    let _ = handle.join();
                    cancelled_before_register = true;
                }
            }
            if cancelled_before_register {
                prog_buf.render_done.store(true, Ordering::Release);
                if let Ok(mut g) = PLAYER.buffer.lock() {
                    if matches!(&g.data, AudioData::Progressive(cur) if Arc::ptr_eq(cur, &prog_buf)) {
                        g.data = AudioData::empty();
                        PLAYER.buffer_gen.fetch_add(1, Ordering::Release);
                    }
                }
                return 0;
            }
        } else {
            prog_buf.render_done.store(true, Ordering::Release);
            if let Ok(mut g) = PLAYER.buffer.lock() {
                if matches!(&g.data, AudioData::Progressive(cur) if Arc::ptr_eq(cur, &prog_buf)) {
                    g.data = AudioData::empty();
                    PLAYER.buffer_gen.fetch_add(1, Ordering::Release);
                }
            }
            return 0;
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
    let (total, buffered, render_done) = PLAYER
        .buffer
        .lock()
        .map(|g| (g.data.total_frames(), g.data.buffered_frames(), g.data.is_render_done()))
        .unwrap_or((0, 0, true));
    if total == 0 || (buffered < total && render_done) {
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
    reset_transport_and_cancel_render(true);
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

pub fn set_audio_gain_db(gain_db: f32) {
    let clamped_db = if gain_db.is_finite() {
        gain_db.clamp(
            -(chipforge_sid_core::loudness::MAX_GAIN_DB as f32),
            chipforge_sid_core::loudness::MAX_GAIN_DB as f32,
        )
    } else {
        0.0
    };
    let linear = 10.0f32.powf(clamped_db / 20.0);
    PLAYER.output_gain_bits.store(linear.to_bits(), Ordering::Relaxed);
}

pub fn get_audio_gain_linear() -> f32 {
    let g = f32::from_bits(PLAYER.output_gain_bits.load(Ordering::Relaxed));
    if g.is_finite() && g >= 0.0 { g } else { 1.0 }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct AudioStatus {
    pub current_frame: usize,
    pub total_frames: usize,
    pub sample_rate: u32,
    pub is_playing: bool,
    pub buffered_frames: usize,
    pub is_rendering: bool,
}

pub fn audio_status() -> AudioStatus {
    let (total, buffered, sr, render_done) = PLAYER
        .buffer
        .lock()
        .map(|g| (
            g.data.total_frames(),
            g.data.buffered_frames(),
            g.data.sample_rate(),
            g.data.is_render_done(),
        ))
        .unwrap_or((0, 0, 44100, true));
    let pos = PLAYER.frame_pos.load(Ordering::Relaxed).min(total);
    let playing = PLAYER.is_playing.load(Ordering::Relaxed);
    let is_rendering = total > 0 && buffered < total && !render_done;
    AudioStatus {
        current_frame: pos,
        total_frames: total,
        sample_rate: sr,
        is_playing: playing,
        buffered_frames: buffered,
        is_rendering,
    }
}

/// Exports the currently loaded stereo PCM buffer as a 16-bit PCM WAV file.
pub fn export_current_wav(path: &str) -> Result<(), String> {
    export_current_wav_normalized(path, 0.0)
}

/// Exports the currently loaded stereo PCM buffer as a 16-bit PCM WAV file with static dB gain.
pub fn export_current_wav_normalized(path: &str, gain_db: f32) -> Result<(), String> {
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
    if export_frames < total_frames {
        return Err("Audio render was cancelled before completion.".to_string());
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
    let clamped_db = if gain_db.is_finite() {
        gain_db.clamp(
            -(chipforge_sid_core::loudness::MAX_GAIN_DB as f32),
            chipforge_sid_core::loudness::MAX_GAIN_DB as f32,
        )
    } else {
        0.0
    };
    let gain_lin = if clamped_db == 0.0 {
        1.0
    } else {
        10.0f32.powf(clamped_db / 20.0)
    };
    let mut raw = Vec::with_capacity(export_frames * 4);
    for f in 0..export_frames {
        let (l, r) = data.sample_lr_with_mute(f, mute_mask, stereo_mode);
        let ql = ((l * gain_lin).clamp(-1.0, 1.0) * 32767.0).round() as i16;
        let qr = ((r * gain_lin).clamp(-1.0, 1.0) * 32767.0).round() as i16;
        raw.extend_from_slice(&ql.to_le_bytes());
        raw.extend_from_slice(&qr.to_le_bytes());
    }
    file.write_all(&raw).map_err(|e| e.to_string())?;
    Ok(())
}
