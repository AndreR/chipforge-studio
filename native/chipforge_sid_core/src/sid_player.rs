//! Standalone pull-based, allocation-free-on-render `.sid` (PSID/RSID) player
//! built on `C64Machine` + `StatefulSidChip` (reSID-fp).

use crate::c64_machine::C64Machine;
use crate::resid_fp::{FilterFp, NTSC_CLOCK_HZ, PAL_CLOCK_HZ};
use crate::sid_parser::{parse_sid, ParsedSidHeader, SidParseError};
use crate::sng_player::{MAX_VOICES, SCOPE_RING_LEN};
use crate::sng_types::{compute_chip_scale, vice_chip_gains};
use crate::stateful_chip::StatefulSidChip;

const DEFAULT_DURATION_SEC: f64 = 180.0;
const FADE_OUT_SEC: f64 = 1.5;
const SILENCE_THRESH: f32 = 1e-4;
const SILENCE_END_SEC: usize = 5;
const SILENCE_GRACE_SEC: usize = 2;
const SNAPSHOT_INTERVAL_SEC: usize = 15;
const MAX_SNAPSHOTS: usize = 20;

pub struct SidPlayer {
    sample_rate: u32,
    header: Option<ParsedSidHeader>,
    subtune: usize,
    machine: C64Machine,
    sids: Vec<StatefulSidChip>,
    chip_is_6581: [bool; 3],
    ntsc_override: Option<bool>,
    stereo_mode: u8,
    mute_mask: u16,
    loop_enabled: bool,
    loop_start_sec: f64,
    loop_end_sec: f64,
    loop_start_snapshot: Option<(usize, C64Machine)>,
    duration_sec: f64,
    cur_sample: usize,
    cycle_accum: f64,
    silent_samples: usize,
    snapshots: Vec<(usize, C64Machine)>,
    snapshot_count: usize,
    scope_rings: [[f32; SCOPE_RING_LEN]; MAX_VOICES],
    bus_rings: [[f32; SCOPE_RING_LEN]; 3],
    scope_write: usize,
    chip_scale: f32,
    chip_gains: [(f32, f32); 3],
    track_voice_filters: bool,
}

impl SidPlayer {
    pub fn new(sample_rate: u32) -> Self {
        let sr = sample_rate.clamp(22_050, 192_000);
        Self {
            sample_rate: sr,
            header: None,
            subtune: 0,
            machine: C64Machine::new(),
            sids: Vec::new(),
            chip_is_6581: [true; 3],
            ntsc_override: None,
            stereo_mode: 2,
            mute_mask: 0,
            loop_enabled: true,
            loop_start_sec: 0.0,
            loop_end_sec: 0.0,
            loop_start_snapshot: None,
            duration_sec: DEFAULT_DURATION_SEC,
            cur_sample: 0,
            cycle_accum: 0.0,
            silent_samples: 0,
            snapshots: Vec::new(),
            snapshot_count: 0,
            scope_rings: [[0.0; SCOPE_RING_LEN]; MAX_VOICES],
            bus_rings: [[0.0; SCOPE_RING_LEN]; 3],
            scope_write: 0,
            chip_scale: compute_chip_scale(1, 0),
            chip_gains: [
                vice_chip_gains(0, 0),
                vice_chip_gains(3, 0),
                vice_chip_gains(6, 0),
            ],
            track_voice_filters: false,
        }
    }

    #[inline]
    fn clock_hz(&self) -> f64 {
        if self.is_ntsc() {
            NTSC_CLOCK_HZ
        } else {
            PAL_CLOCK_HZ
        }
    }

    pub fn is_ntsc(&self) -> bool {
        self.ntsc_override
            .unwrap_or_else(|| self.header.as_ref().is_some_and(|h| h.clock.is_ntsc_default()))
    }

    pub fn load_sid(
        &mut self,
        bytes: &[u8],
        subtune: Option<usize>,
    ) -> Result<&ParsedSidHeader, SidParseError> {
        let header = parse_sid(bytes)?;
        let default_sub = header.start_song.saturating_sub(1) as usize;
        let sub = subtune.unwrap_or(default_sub).min(header.songs.saturating_sub(1) as usize);
        self.chip_is_6581 = [
            header.sid_models[0].is_6581_default(),
            header.sid_models[1].is_6581_default(),
            header.sid_models[2].is_6581_default(),
        ];
        self.subtune = sub;
        self.mute_mask = 0;
        self.ntsc_override = None;
        self.loop_start_sec = 0.0;
        self.loop_end_sec = 0.0;
        self.loop_start_snapshot = None;
        self.duration_sec = DEFAULT_DURATION_SEC;
        self.init_runtime(&header, sub);
        self.header = Some(header);
        Ok(self.header.as_ref().expect("header just loaded"))
    }

    pub fn set_subtune(&mut self, subtune: usize) -> Result<&ParsedSidHeader, SidParseError> {
        let Some(header) = self.header.clone() else {
            return Err(SidParseError::TooSmall);
        };
        let sub = subtune.min(header.songs.saturating_sub(1) as usize);
        self.subtune = sub;
        self.mute_mask = 0;
        self.loop_start_sec = 0.0;
        self.loop_end_sec = 0.0;
        self.loop_start_snapshot = None;
        self.init_runtime(&header, sub);
        Ok(self.header.as_ref().expect("header present"))
    }

    fn build_sids(&self, num_sids: usize) -> Vec<StatefulSidChip> {
        let clock = self.clock_hz();
        (0..num_sids.clamp(1, 3))
            .map(|c| {
                let mut chip = StatefulSidChip::new_with_clock(
                    self.chip_is_6581[c],
                    self.sample_rate,
                    clock,
                    false,
                );
                let base = c * 3;
                for v in 0..3 {
                    chip.set_voice_mute(v, (self.mute_mask & (1 << (base + v))) != 0);
                }
                chip
            })
            .collect()
    }

    pub fn set_track_voice_filters(&mut self, enabled: bool) {
        self.track_voice_filters = enabled;
        for sid in &mut self.sids {
            sid.set_track_voice_filters(enabled);
        }
    }

    pub fn chip_scale(&self) -> f32 {
        self.chip_scale
    }

    /// Renders a single stereo sample plus per-chip pre-filter voice scopes, post-filter voice mix taps,
    /// and `$D400..=$D418` register snapshots with zero heap allocations.
    /// Returns `None` when the non-looping tune has ended.
    pub fn render_sample_with_telemetry(
        &mut self,
        out_pre: &mut [[f32; 3]; 3],
        out_post: &mut [[f32; 3]; 3],
        out_regs: &mut [[u8; 25]; 3],
    ) -> Option<(f32, f32)> {
        if self.header.is_none() || self.sids.is_empty() {
            return None;
        }
        let sr = self.sample_rate as f64;
        let cur_sec = self.cur_sample as f64 / sr;
        if !self.loop_enabled && self.duration_sec > 0.0 && cur_sec >= self.duration_sec {
            return None;
        }
        let cycles_per_sample = self.clock_hz() / sr;
        self.cycle_accum += cycles_per_sample;
        let n_cyc = self.cycle_accum as u32;
        self.cycle_accum -= n_cyc as f64;
        if n_cyc > 0 {
            self.machine.step_cycles(n_cyc, Some(&mut self.sids));
        }

        let num_chips = self.sids.len();
        let mut l = 0.0f32;
        let mut r = 0.0f32;
        for c_idx in 0..num_chips {
            let (s, vs, vs_filt) = self.sids[c_idx].finish_sample_with_voices_and_filtered();
            let scaled = s * self.chip_scale;
            let (gl, gr) = self.chip_gains[c_idx];
            l += scaled * gl;
            r += scaled * gr;
            if c_idx < 3 {
                out_pre[c_idx] = vs;
                out_post[c_idx] = vs_filt;
                out_regs[c_idx] = self.sids[c_idx].regs_snapshot();
            }
        }
        if !self.loop_enabled && self.duration_sec > FADE_OUT_SEC && cur_sec > self.duration_sec - FADE_OUT_SEC {
            let rem = ((self.duration_sec - cur_sec) / FADE_OUT_SEC).clamp(0.0, 1.0) as f32;
            l *= rem;
            r *= rem;
            for post_chip in out_post.iter_mut().take(num_chips.min(3)) {
                for s in post_chip.iter_mut() {
                    *s *= rem;
                }
            }
        }
        self.cur_sample = self.cur_sample.saturating_add(1);
        Some((l, r))
    }

    fn init_runtime(&mut self, header: &ParsedSidHeader, subtune: usize) {
        let n_sids = header.num_sids.clamp(1, 3);
        let is_ntsc = self
            .ntsc_override
            .unwrap_or_else(|| header.clock.is_ntsc_default());
        self.sids = self.build_sids(n_sids);
        if self.track_voice_filters {
            for sid in &mut self.sids {
                sid.set_track_voice_filters(true);
            }
        }
        self.machine = C64Machine::new();
        self.machine
            .init_subtune(header, subtune, is_ntsc, &mut self.sids);
        self.update_stereo_gains(n_sids);
        self.cur_sample = 0;
        self.cycle_accum = 0.0;
        self.silent_samples = 0;
        if self.snapshots.len() < MAX_SNAPSHOTS {
            self.snapshots.resize_with(MAX_SNAPSHOTS, || (0, C64Machine::new()));
        }
        self.snapshots[0].0 = 0;
        self.snapshots[0].1.copy_from(&self.machine);
        self.snapshot_count = 1;
        self.loop_start_snapshot = None;
        for ring in self.scope_rings.iter_mut().chain(self.bus_rings.iter_mut()) {
            ring.fill(0.0);
        }
        self.scope_write = 0;
    }

    fn update_stereo_gains(&mut self, n_sids: usize) {
        let eff_mode = if n_sids >= 2 { self.stereo_mode } else { 0 };
        self.chip_scale = compute_chip_scale(n_sids, eff_mode);
        self.chip_gains = [
            vice_chip_gains(0, eff_mode),
            vice_chip_gains(3, eff_mode),
            vice_chip_gains(6, eff_mode),
        ];
    }

    pub fn set_chip_is_6581(&mut self, chip_idx: usize, is_6581: bool) {
        if chip_idx >= 3 || self.chip_is_6581[chip_idx] == is_6581 {
            return;
        }
        self.chip_is_6581[chip_idx] = is_6581;
        if let Some(old) = self.sids.get(chip_idx) {
            let mut next = StatefulSidChip::new_with_clock(
                is_6581,
                self.sample_rate,
                self.clock_hz(),
                false,
            );
            old.replay_regs_into(&mut next);
            self.sids[chip_idx] = next;
        }
    }

    pub fn set_ntsc(&mut self, is_ntsc: bool) {
        if self.ntsc_override == Some(is_ntsc) || (self.ntsc_override.is_none() && self.is_ntsc() == is_ntsc) {
            self.ntsc_override = Some(is_ntsc);
            return;
        }
        self.ntsc_override = Some(is_ntsc);
        self.machine.set_ntsc(is_ntsc);
        self.snapshot_count = 0;
        self.loop_start_snapshot = None;
        let clock = self.clock_hz();
        for (c, sid) in self.sids.iter_mut().enumerate() {
            let mut next = StatefulSidChip::new_with_clock(
                self.chip_is_6581[c],
                self.sample_rate,
                clock,
                false,
            );
            sid.replay_regs_into(&mut next);
            *sid = next;
        }
        if self.header.is_some() && self.loop_enabled && self.loop_end_sec > self.loop_start_sec + 0.1 {
            self.rebuild_loop_start_snapshot();
        }
    }

    pub fn set_stereo_mode(&mut self, mode: u8) {
        self.stereo_mode = mode.min(2);
        self.update_stereo_gains(self.num_sids());
    }

    pub fn set_mute_mask(&mut self, mask: u16) {
        self.mute_mask = mask;
        for (c, sid) in self.sids.iter_mut().enumerate() {
            let base = c * 3;
            for v in 0..3 {
                sid.set_voice_mute(v, (mask & (1 << (base + v))) != 0);
            }
        }
    }

    pub fn set_duration_sec(&mut self, sec: f64) {
        if sec.is_finite() && sec >= 1.0 {
            self.duration_sec = sec.clamp(1.0, 3600.0);
        }
    }

    fn rebuild_loop_start_snapshot(&mut self) {
        self.loop_start_snapshot = None;
        if !(self.loop_enabled && self.loop_end_sec > self.loop_start_sec + 0.1) {
            return;
        }
        let Some(header) = self.header.clone() else {
            return;
        };
        let n_sids = header.num_sids.clamp(1, 3);
        let start_sample = (self.loop_start_sec * self.sample_rate as f64).round() as usize;
        let (snap_sample, mut snap_machine) = self.snapshots[..self.snapshot_count]
            .iter()
            .rev()
            .find(|(s, _)| *s <= start_sample)
            .map(|(s, m)| (*s, m.clone()))
            .unwrap_or_else(|| {
                let mut m = C64Machine::new();
                let mut tmp = self.build_sids(n_sids);
                m.init_subtune(&header, self.subtune, self.is_ntsc(), &mut tmp);
                (0, m)
            });
        snap_machine.set_ntsc(self.is_ntsc());
        let remaining_samples = start_sample.saturating_sub(snap_sample);
        let cycles_per_sample = self.clock_hz() / self.sample_rate as f64;
        let fast_cycles = (remaining_samples as f64 * cycles_per_sample) as u64;
        if fast_cycles > 0 {
            let mut rem = fast_cycles;
            while rem > 0 {
                let chunk = rem.min(50_000) as u32;
                snap_machine.step_cycles(chunk, None);
                rem -= chunk as u64;
            }
        }
        self.loop_start_snapshot = Some((start_sample, snap_machine));
    }

    pub fn set_loop_sec(&mut self, enabled: bool, start_sec: f64, end_sec: f64) {
        self.loop_enabled = enabled;
        let max_sec = self.duration_sec.max(3600.0);
        self.loop_start_sec = if start_sec.is_finite() {
            start_sec.clamp(0.0, max_sec)
        } else {
            0.0
        };
        self.loop_end_sec = if end_sec.is_finite() && end_sec > self.loop_start_sec + 0.1 {
            end_sec.min(max_sec)
        } else {
            0.0
        };
        if self.loop_end_sec <= self.loop_start_sec + 0.1 {
            self.loop_end_sec = 0.0;
        }
        self.rebuild_loop_start_snapshot();
    }

    pub fn seek_sec(&mut self, target_sec: f64) {
        if !target_sec.is_finite() {
            return;
        }
        let Some(header) = self.header.clone() else {
            return;
        };
        let clamped_sec = target_sec.clamp(0.0, self.duration_sec.max(3600.0));
        let target_sample = (clamped_sec * self.sample_rate as f64).round() as usize;
        let n_sids = header.num_sids.clamp(1, 3);

        let snap_sample = if let Some((s, snap_machine)) = self.snapshots[..self.snapshot_count]
            .iter()
            .rev()
            .find(|(s, _)| *s <= target_sample)
        {
            self.machine.copy_from(snap_machine);
            *s
        } else {
            let mut tmp = self.build_sids(n_sids);
            self.machine
                .init_subtune(&header, self.subtune, self.is_ntsc(), &mut tmp);
            0
        };
        self.machine.set_ntsc(self.is_ntsc());
        self.sids = self.build_sids(n_sids);

        let remaining_samples = target_sample.saturating_sub(snap_sample);
        let settle_samples = ((self.sample_rate as usize) / 50).min(remaining_samples);
        let fast_samples = remaining_samples - settle_samples;
        let cycles_per_sample = self.clock_hz() / self.sample_rate as f64;

        let fast_cycles = (fast_samples as f64 * cycles_per_sample) as u64;
        if fast_cycles > 0 {
            let mut rem = fast_cycles;
            while rem > 0 {
                let chunk = rem.min(50_000) as u32;
                self.machine.step_cycles(chunk, None);
                rem -= chunk as u64;
            }
        }

        // Replay shadow SID registers captured during init/fast-forward before settling audio.
        for (c, sid) in self.sids.iter_mut().enumerate() {
            if c < 3 {
                for r in 0..25 {
                    sid.write_reg(r as u8, self.machine.sid_shadow_regs[c][r]);
                }
            }
        }

        let mut acc = 0.0f64;
        for _ in 0..settle_samples {
            acc += cycles_per_sample;
            let n_cyc = acc as u32;
            acc -= n_cyc as f64;
            self.machine.step_cycles(n_cyc, Some(&mut self.sids));
            for sid in &mut self.sids {
                let _ = sid.finish_sample_with_voices();
            }
        }

        self.cur_sample = target_sample;
        self.cycle_accum = acc;
        self.silent_samples = 0;
        for ring in self.scope_rings.iter_mut().chain(self.bus_rings.iter_mut()) {
            ring.fill(0.0);
        }
        self.scope_write = 0;
    }

    /// Renders stereo audio into caller-owned buffers with zero heap allocations.
    /// Returns `true` while playing, `false` when ended (loop disabled).
    pub fn render(&mut self, out_l: &mut [f32], out_r: &mut [f32]) -> bool {
        let n = out_l.len().min(out_r.len());
        out_l[..n].fill(0.0);
        out_r[..n].fill(0.0);
        if self.header.is_none() || self.sids.is_empty() {
            return false;
        }

        let sr = self.sample_rate as f64;
        let cycles_per_sample = self.clock_hz() / sr;
        let num_chips = self.sids.len();
        let snap_interval = SNAPSHOT_INTERVAL_SEC * self.sample_rate as usize;
        let silence_limit = SILENCE_END_SEC * self.sample_rate as usize;
        let silence_grace = SILENCE_GRACE_SEC * self.sample_rate as usize;

        for i in 0..n {
            let cur_sec = self.cur_sample as f64 / sr;
            if self.loop_enabled && self.loop_end_sec > self.loop_start_sec + 0.1 && cur_sec >= self.loop_end_sec {
                if let Some((loop_sample, ref snap)) = self.loop_start_snapshot {
                    self.machine.copy_from(snap);
                    for (c, sid) in self.sids.iter_mut().enumerate() {
                        if c < 3 {
                            for r in 0..25 {
                                sid.write_reg(r as u8, self.machine.sid_shadow_regs[c][r]);
                            }
                        }
                    }
                    self.cur_sample = loop_sample;
                    self.cycle_accum = 0.0;
                    self.silent_samples = 0;
                    for ring in self.scope_rings.iter_mut().chain(self.bus_rings.iter_mut()) {
                        ring.fill(0.0);
                    }
                    self.scope_write = 0;
                } else {
                    self.seek_sec(self.loop_start_sec);
                }
            } else if self.loop_enabled {
                if self.cur_sample > silence_grace && self.silent_samples >= silence_limit && self.snapshot_count > 0 {
                    let (snap_sample, ref snap) = self.snapshots[0];
                    self.machine.copy_from(snap);
                    for (c, sid) in self.sids.iter_mut().enumerate() {
                        if c < 3 {
                            for r in 0..25 {
                                sid.write_reg(r as u8, self.machine.sid_shadow_regs[c][r]);
                            }
                        }
                    }
                    self.cur_sample = snap_sample;
                    self.cycle_accum = 0.0;
                    self.silent_samples = 0;
                    for ring in self.scope_rings.iter_mut().chain(self.bus_rings.iter_mut()) {
                        ring.fill(0.0);
                    }
                    self.scope_write = 0;
                }
            } else if !self.loop_enabled {
                if self.duration_sec > 0.0 && cur_sec >= self.duration_sec {
                    return false;
                }
                if self.cur_sample > silence_grace && self.silent_samples >= silence_limit {
                    return false;
                }
            }

            if snap_interval > 0
                && self.cur_sample > 0
                && (self.cur_sample % snap_interval) == 0
                && self.snapshot_count < MAX_SNAPSHOTS
                && self.snapshots[..self.snapshot_count]
                    .last()
                    .is_none_or(|(s, _)| *s < self.cur_sample)
            {
                let idx = self.snapshot_count;
                self.snapshots[idx].0 = self.cur_sample;
                self.snapshots[idx].1.copy_from(&self.machine);
                self.snapshot_count += 1;
            }

            self.cycle_accum += cycles_per_sample;
            let n_cyc = self.cycle_accum as u32;
            self.cycle_accum -= n_cyc as f64;
            if n_cyc > 0 {
                self.machine.step_cycles(n_cyc, Some(&mut self.sids));
            }

            let mut l = 0.0f32;
            let mut r = 0.0f32;
            let sw = self.scope_write;
            for c_idx in 0..num_chips {
                let (s, vs) = self.sids[c_idx].finish_sample_with_voices();
                let scaled = s * self.chip_scale;
                self.bus_rings[c_idx][sw] = scaled;
                let (gl, gr) = self.chip_gains[c_idx];
                l += scaled * gl;
                r += scaled * gr;

                let regs = self.sids[c_idx].regs_snapshot();
                let mv = (regs[24] & 0x0F) as f32 / 15.0;
                let v_base = c_idx * 3;
                for (v, &sample) in vs.iter().enumerate() {
                    let gv = v_base + v;
                    if gv < MAX_VOICES {
                        self.scope_rings[gv][sw] = sample * mv;
                    }
                }
            }

            if !self.loop_enabled && self.duration_sec > FADE_OUT_SEC && cur_sec > self.duration_sec - FADE_OUT_SEC {
                let rem = ((self.duration_sec - cur_sec) / FADE_OUT_SEC).clamp(0.0, 1.0) as f32;
                l *= rem;
                r *= rem;
            }

            if l.abs().max(r.abs()) < SILENCE_THRESH {
                self.silent_samples = self.silent_samples.saturating_add(1);
            } else {
                self.silent_samples = 0;
            }

            out_l[i] = l;
            out_r[i] = r;
            self.scope_write = (sw + 1) & (SCOPE_RING_LEN - 1);
            self.cur_sample = self.cur_sample.saturating_add(1);
        }
        true
    }

    pub fn copy_chip_regs(&self, chip_idx: usize, out: &mut [u8]) {
        let n = out.len().min(25);
        if n == 0 {
            return;
        }
        if let Some(sid) = self.sids.get(chip_idx) {
            out[..n].copy_from_slice(&sid.regs_snapshot()[..n]);
        } else {
            out[..n].fill(0);
        }
    }

    pub fn copy_voice_scope(&self, voice_idx: usize, out: &mut [f32]) {
        if voice_idx >= MAX_VOICES {
            out.fill(0.0);
            return;
        }
        let ring = &self.scope_rings[voice_idx];
        let count = out.len().min(SCOPE_RING_LEN);
        let start = self.scope_write.wrapping_sub(count) & (SCOPE_RING_LEN - 1);
        for (dst_i, dst) in out.iter_mut().take(count).enumerate() {
            *dst = ring[(start + dst_i) & (SCOPE_RING_LEN - 1)];
        }
    }

    pub fn copy_chip_bus_scope(&self, chip_idx: usize, out: &mut [f32]) {
        let Some(ring) = self.bus_rings.get(chip_idx) else {
            out.fill(0.0);
            return;
        };
        let count = out.len().min(SCOPE_RING_LEN);
        let start = self.scope_write.wrapping_sub(count) & (SCOPE_RING_LEN - 1);
        for (dst_i, dst) in out.iter_mut().take(count).enumerate() {
            *dst = ring[(start + dst_i) & (SCOPE_RING_LEN - 1)];
        }
    }

    pub fn chip_cutoff_hz(&self, chip_idx: usize) -> f64 {
        let Some(sid) = self.sids.get(chip_idx) else {
            return 0.0;
        };
        let regs = sid.regs_snapshot();
        let fc11 = ((regs[21] & 0x07) as u16) | ((regs[22] as u16) << 3);
        FilterFp::cutoff_hz_for_fc(fc11, self.chip_is_6581[chip_idx])
    }

    pub fn playhead_sec(&self) -> f64 {
        self.cur_sample as f64 / self.sample_rate as f64
    }

    pub fn frame_count(&self) -> u32 {
        self.machine.frame_count
    }

    pub fn effective_hz(&self) -> f32 {
        self.machine.effective_hz
    }

    pub fn num_sids(&self) -> usize {
        self.header.as_ref().map_or(0, |h| h.num_sids)
    }

    pub fn sid_addresses(&self) -> [u16; 3] {
        self.header
            .as_ref()
            .map_or([0xD400, 0xD420, 0xD440], |h| h.sid_addresses)
    }

    pub fn chip_is_6581(&self) -> [bool; 3] {
        self.chip_is_6581
    }

    pub fn subtune_index(&self) -> usize {
        self.subtune
    }

    pub fn duration_sec(&self) -> f64 {
        self.duration_sec
    }

    pub fn header(&self) -> Option<&ParsedSidHeader> {
        self.header.as_ref()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Builds a minimal PSID v2/v3/v4 fixture whose `init` sets volume + waveform and
    /// `play` increments frequency slightly each frame.
    fn build_tone_psid(
        version: u16,
        flags: u16,
        second_sid: u8,
        third_sid: u8,
        speed_flags: u32,
        init_code: &[u8],
        play_code: &[u8],
    ) -> Vec<u8> {
        let mut payload = vec![0u8; 0x80];
        payload[..init_code.len()].copy_from_slice(init_code);
        payload[0x40..0x40 + play_code.len()].copy_from_slice(play_code);

        let mut buf = vec![0u8; 0x7C];
        buf[..4].copy_from_slice(b"PSID");
        buf[4..6].copy_from_slice(&version.to_be_bytes());
        buf[6..8].copy_from_slice(&0x007Cu16.to_be_bytes());
        buf[8..10].copy_from_slice(&0x1000u16.to_be_bytes()); // load
        buf[10..12].copy_from_slice(&0x1000u16.to_be_bytes()); // init
        buf[12..14].copy_from_slice(&0x1040u16.to_be_bytes()); // play
        buf[14..16].copy_from_slice(&1u16.to_be_bytes()); // songs
        buf[16..18].copy_from_slice(&1u16.to_be_bytes()); // startSong
        buf[18..22].copy_from_slice(&speed_flags.to_be_bytes());
        buf[0x16..0x1A].copy_from_slice(b"Tone");
        buf[0x76..0x78].copy_from_slice(&flags.to_be_bytes());
        buf[0x7A] = second_sid;
        buf[0x7B] = third_sid;
        buf.extend_from_slice(&payload);
        buf
    }

    #[test]
    fn plays_1sid_psid_and_seeks_cleanly() {
        // init: VOL=$0F, AD=$00, SR=$F0, FREQ=$1000, CTRL=$21 (saw+gate), RTS
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0x00, 0x8D, 0x05, 0xD4,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,
            0xA9, 0x00, 0x8D, 0x00, 0xD4,
            0xA9, 0x10, 0x8D, 0x01, 0xD4,
            0xA9, 0x21, 0x8D, 0x04, 0xD4,
            0x60,
        ];
        // play: INC $D401 (sweep freq hi) - actually use RAM counter $02 so it reads reliably
        let play = [0xEE, 0x01, 0xD4, 0x60];
        let psid = build_tone_psid(2, (1 << 2) | (2 << 4), 0, 0, 0, &init, &play);

        let mut player = SidPlayer::new(44_100);
        let hdr = player.load_sid(&psid, None).expect("load psid");
        assert_eq!(hdr.num_sids, 1);
        assert!(!player.chip_is_6581()[0]);

        let mut l = vec![0.0f32; 2205];
        let mut r = vec![0.0f32; 2205];
        assert!(player.render(&mut l, &mut r));
        let peak = l.iter().fold(0.0f32, |m, &x| m.max(x.abs()));
        assert!(peak > 0.01, "expected audible PSID output, got peak={peak}");

        player.seek_sec(0.5);
        assert!((player.playhead_sec() - 0.5).abs() < 0.001);
        assert!(player.render(&mut l, &mut r));
        let peak2 = l.iter().fold(0.0f32, |m, &x| m.max(x.abs()));
        assert!(peak2 > 0.01, "expected audible output after seek, got peak={peak2}");
    }

    #[test]
    fn decodes_2sid_and_3sid_addresses_and_plays_all_chips() {
        // Drive SID1 ($D400), SID2 ($D500), SID3 ($DE00)
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4, 0x8D, 0x18, 0xD5, 0x8D, 0x18, 0xDE,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4, 0x8D, 0x06, 0xD5, 0x8D, 0x06, 0xDE,
            0xA9, 0x10, 0x8D, 0x01, 0xD4, 0x8D, 0x01, 0xD5, 0x8D, 0x01, 0xDE,
            0xA9, 0x11, 0x8D, 0x04, 0xD4, 0x8D, 0x04, 0xD5, 0x8D, 0x04, 0xDE,
            0x60,
        ];
        let psid = build_tone_psid(4, (1 << 2) | (2 << 4), 0x50, 0xE0, 0, &init, &[0x60]);
        let mut player = SidPlayer::new(22_050);
        player.load_sid(&psid, None).expect("load 3sid");
        assert_eq!(player.num_sids(), 3);
        assert_eq!(player.sid_addresses(), [0xD400, 0xD500, 0xDE00]);

        let mut l = vec![0.0f32; 2048];
        let mut r = vec![0.0f32; 2048];
        assert!(player.render(&mut l, &mut r));
        let mut regs = [0u8; 25];
        for c in 0..3 {
            player.copy_chip_regs(c, &mut regs);
            assert_eq!(regs[4], 0x11, "chip {c} ctrl reg");
            assert_eq!(regs[24], 0x0F, "chip {c} vol reg");
        }
    }

    #[test]
    fn silence_detection_stops_non_looping_sid() {
        let psid = build_tone_psid(2, (1 << 2) | (2 << 4), 0, 0, 0, &[0x60], &[0x60]);
        let mut player = SidPlayer::new(22_050);
        player.load_sid(&psid, None).expect("load silent");
        player.set_loop_sec(false, 0.0, 0.0);
        let mut l = [0.0f32; 1024];
        let mut r = [0.0f32; 1024];
        let mut alive = true;
        for _ in 0..200 {
            alive = player.render(&mut l, &mut r);
            if !alive {
                break;
            }
        }
        assert!(!alive, "silent non-looping SID must terminate via silence detection");
    }

    #[test]
    fn rsid_boot_cia1_irq_drives_ea31_jiffy_clock() {
        // RSID that relies on boot-enabled CIA1 Timer A IRQ + $EA31 incrementing $A2.
        let init = [
            0x78,                         // SEI
            0xA9, 0x31, 0x8D, 0x14, 0x03, // vector -> $EA31
            0xA9, 0xEA, 0x8D, 0x15, 0x03,
            0xA9, 0x00, 0x85, 0xA2,       // jiffy = 0
            0x58,                         // CLI
            0xA5, 0xA2, 0xF0, 0xFC,       // wait until $EA31 increments $A2
            0xA9, 0x0F, 0x8D, 0x18, 0xD4, // VOL=$0F
            0xA9, 0xF0, 0x8D, 0x06, 0xD4, // SR=$F0
            0xA9, 0x10, 0x8D, 0x01, 0xD4, // FREQ HI=$10
            0xA9, 0x21, 0x8D, 0x04, 0xD4, // SAW+GATE
            0x60,                         // RTS
        ];
        let mut rsid = build_tone_psid(2, (1 << 2) | (2 << 4), 0, 0, 0, &init, &[0x60]);
        rsid[..4].copy_from_slice(b"RSID");
        rsid[12..14].copy_from_slice(&0u16.to_be_bytes()); // play = 0

        let mut player = SidPlayer::new(22_050);
        player.load_sid(&rsid, None).expect("load rsid");
        let mut l = vec![0.0f32; 2205];
        let mut r = vec![0.0f32; 2205];
        assert!(player.render(&mut l, &mut r));
        let peak = l.iter().fold(0.0f32, |m, &x| m.max(x.abs()));
        assert!(peak > 0.01, "expected RSID jiffy-clock tune to play, got peak={peak}");
    }

    #[test]
    fn psid_high_play_addr_banks_out_kernal_after_init_restores_37() {
        // init writes a play routine to $F600 (RAM under KERNAL) then restores $01 = $37 before RTS.
        let init = [
            0xA9, 0x35, 0x85, 0x01,       // $01 = $35 (RAM under KERNAL)
            0xA2, 0x00,                   // LDX #0
            0xBD, 0x20, 0x10,             // LDA $1020,X
            0x9D, 0x00, 0xF6,             // STA $F600,X
            0xE8,                         // INX
            0xE0, 0x19,                   // CPX #25
            0xD0, 0xF5,                   // BNE -11
            0xA9, 0x37, 0x85, 0x01,       // restore $01 = $37
            0x60,                         // RTS
        ];
        let play_body = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,
            0xA9, 0x10, 0x8D, 0x01, 0xD4,
            0xA9, 0x21, 0x8D, 0x04, 0xD4,
            0x60,
        ];
        let mut payload = vec![0u8; 0x60];
        payload[..init.len()].copy_from_slice(&init);
        payload[0x20..0x20 + play_body.len()].copy_from_slice(&play_body);

        let mut psid = vec![0u8; 0x7C];
        psid[..4].copy_from_slice(b"PSID");
        psid[4..6].copy_from_slice(&2u16.to_be_bytes());
        psid[6..8].copy_from_slice(&0x007Cu16.to_be_bytes());
        psid[8..10].copy_from_slice(&0x1000u16.to_be_bytes());
        psid[10..12].copy_from_slice(&0x1000u16.to_be_bytes());
        psid[12..14].copy_from_slice(&0xF600u16.to_be_bytes());
        psid[14..16].copy_from_slice(&1u16.to_be_bytes());
        psid[16..18].copy_from_slice(&1u16.to_be_bytes());
        psid[0x76..0x78].copy_from_slice(&((1u16 << 2) | (2u16 << 4)).to_be_bytes());
        psid.extend_from_slice(&payload);

        let mut player = SidPlayer::new(22_050);
        player.load_sid(&psid, None).expect("load psid");
        let mut l = vec![0.0f32; 2205];
        let mut r = vec![0.0f32; 2205];
        assert!(player.render(&mut l, &mut r));
        let peak = l.iter().fold(0.0f32, |m, &x| m.max(x.abs()));
        assert!(peak > 0.01, "expected $F600 play routine to run after $01=$37 restore, got peak={peak}");
    }

    #[test]
    fn rsid_boot_interrupts_enabled_services_irq_in_infinite_init_loop() {
        // RSID installs $0314/$0315 IRQ handler and loops forever without executing CLI.
        let init = [
            0xA9, 0x40, 0x8D, 0x14, 0x03, // IRQ -> $1040
            0xA9, 0x10, 0x8D, 0x15, 0x03,
            0x4C, 0x0A, 0x10,             // JMP $100A (no CLI!)
        ];
        let irq = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,
            0xA9, 0x10, 0x8D, 0x01, 0xD4,
            0xA9, 0x21, 0x8D, 0x04, 0xD4,
            0x4C, 0x31, 0xEA,             // JMP $EA31
        ];
        let mut rsid = build_tone_psid(2, (1 << 2) | (2 << 4), 0, 0, 0, &init, &irq);
        rsid[..4].copy_from_slice(b"RSID");
        rsid[12..14].copy_from_slice(&0u16.to_be_bytes());

        let mut player = SidPlayer::new(22_050);
        player.load_sid(&rsid, None).expect("load rsid");
        let mut l = vec![0.0f32; 2205];
        let mut r = vec![0.0f32; 2205];
        assert!(player.render(&mut l, &mut r));
        let peak = l.iter().fold(0.0f32, |m, &x| m.max(x.abs()));
        assert!(peak > 0.01, "expected RSID IRQ to fire without explicit CLI, got peak={peak}");
    }

    #[test]
    fn seek_sec_ignores_non_finite_values_and_clamps_bounds() {
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,
            0xA9, 0x10, 0x8D, 0x01, 0xD4,
            0xA9, 0x21, 0x8D, 0x04, 0xD4,
            0x60,
        ];
        let psid = build_tone_psid(2, (1 << 2) | (2 << 4), 0, 0, 0, &init, &[0x60]);
        let mut player = SidPlayer::new(22_050);
        player.load_sid(&psid, None).expect("load psid");

        player.seek_sec(0.5);
        let pos = player.playhead_sec();
        assert!((pos - 0.5).abs() < 0.001);

        player.seek_sec(f64::INFINITY);
        assert!((player.playhead_sec() - pos).abs() < 1e-6);

        player.seek_sec(f64::NAN);
        assert!((player.playhead_sec() - pos).abs() < 1e-6);

        player.seek_sec(-10.0);
        assert_eq!(player.playhead_sec(), 0.0);
    }

    #[test]
    fn ab_loop_wraps_via_precomputed_snapshot() {
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0xF0, 0x8D, 0x06, 0xD4,
            0xA9, 0x10, 0x8D, 0x01, 0xD4,
            0xA9, 0x21, 0x8D, 0x04, 0xD4,
            0x60,
        ];
        let psid = build_tone_psid(2, (1 << 2) | (2 << 4), 0, 0, 0, &init, &[0xEE, 0x01, 0xD4, 0x60]);
        let mut player = SidPlayer::new(22_050);
        player.load_sid(&psid, None).expect("load psid");
        player.set_loop_sec(true, 0.1, 0.3);
        assert!(player.loop_start_snapshot.is_some());

        let mut l = vec![0.0f32; 2205];
        let mut r = vec![0.0f32; 2205];
        for _ in 0..5 {
            assert!(player.render(&mut l, &mut r));
        }
        assert!(player.playhead_sec() < 0.35, "playhead={}", player.playhead_sec());

        player.set_ntsc(true);
        assert!(
            player.loop_start_snapshot.is_some(),
            "loop_start_snapshot must be rebuilt after set_ntsc() with active A-B loop"
        );
        for _ in 0..5 {
            assert!(player.render(&mut l, &mut r));
        }
        assert!(player.playhead_sec() < 0.35, "playhead after ntsc switch={}", player.playhead_sec());
    }
}
