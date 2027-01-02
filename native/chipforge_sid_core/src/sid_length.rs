//! Fast CPU-only `.sid` structure analyzer (silence-end & verified loop detection).
//!
//! Runs only the MOS 6510 + VIC/CIA machine without audio DSP synthesis, so several
//! minutes of C64 music scan in a fraction of a second inside a Web Worker.

use crate::c64_machine::C64Machine;
use crate::resid_fp::{NTSC_CLOCK_HZ, PAL_CLOCK_HZ};
use crate::sid_parser::{parse_sid, SidParseError};
use std::collections::HashSet;

const SILENCE_END_SEC: f64 = 4.0;
const SILENCE_TAIL_SEC: f64 = 1.5;
const FALLBACK_DURATION_SEC: f64 = 180.0;
const MIN_SCAN_FOR_LOOP_SEC: f64 = 20.0;
const MIN_LOOP_PERIOD_SEC: f64 = 4.0;
const MIN_VERIFY_SEC: f64 = 25.0;
const SHORT_LOOP_DOUBLE_SEC: f64 = 30.0;
const ANCHOR_LEN: usize = 8;
const MAX_CANDIDATES: usize = 128;

/// Approximate MOS 6581/8580 hardware envelope release durations (seconds) per SR low nibble.
/// Prevents ambient/pad tunes with long gate-off release tails (e.g. R=0xD..0xF = 9–24s)
/// from triggering premature silence-end detection.
const SID_RELEASE_SEC: [f64; 16] = [
    0.006, 0.024, 0.048, 0.072, 0.114, 0.168, 0.204, 0.240,
    0.300, 0.750, 1.500, 2.400, 3.000, 9.000, 15.000, 24.000,
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SidEndKind {
    Silence,
    Loop,
    Fallback,
}

impl SidEndKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Silence => "silence",
            Self::Loop => "loop",
            Self::Fallback => "fallback",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SidStructureReport {
    pub kind: SidEndKind,
    pub duration_sec: f64,
    pub loop_start_sec: f64,
    pub loop_end_sec: f64,
    pub scanned_sec: f64,
}

#[inline]
fn fnv_byte(h: &mut u64, b: u8) {
    *h ^= b as u64;
    *h = h.wrapping_mul(0x0000_0100_0000_01B3);
}

#[inline]
fn frame_hash(regs: &[[u8; 25]; 3], num_sids: usize, d418_writes: u32) -> u64 {
    let mut h = 0xCBF2_9CE4_8422_2325u64;
    for chip in regs.iter().take(num_sids) {
        for v in 0..3 {
            let base = v * 7;
            let ctrl = chip[base + 4];
            if (ctrl & 0x01) != 0 {
                fnv_byte(&mut h, chip[base]);
                fnv_byte(&mut h, chip[base + 1]);
                fnv_byte(&mut h, chip[base + 2]);
                fnv_byte(&mut h, chip[base + 3] & 0x0F);
                fnv_byte(&mut h, ctrl);
                fnv_byte(&mut h, chip[base + 5]);
                fnv_byte(&mut h, chip[base + 6]);
            } else {
                fnv_byte(&mut h, 0);
            }
        }
        let res_filt = chip[23];
        let mode_vol = chip[24];
        if (res_filt & 0x07) != 0 {
            fnv_byte(&mut h, chip[21] & 0x07);
            fnv_byte(&mut h, chip[22]);
            fnv_byte(&mut h, res_filt);
            fnv_byte(&mut h, mode_vol);
        } else {
            fnv_byte(&mut h, mode_vol & 0x0F);
        }
    }
    fnv_byte(&mut h, d418_writes.min(8) as u8);
    h
}

#[inline]
fn is_frame_active(regs: &[[u8; 25]; 3], num_sids: usize, d418_writes: u32) -> bool {
    if d418_writes >= 4 {
        return true;
    }
    for chip in regs.iter().take(num_sids) {
        if (chip[24] & 0x0F) == 0 {
            continue;
        }
        for v in 0..3 {
            let ctrl = chip[v * 7 + 4];
            if (ctrl & 0x01) != 0 && (ctrl & 0xF0) != 0 {
                return true;
            }
        }
    }
    false
}

/// Analyzes a `.sid` file without audio DSP synthesis to detect natural silence ends
/// or verified periodic loops (avoiding A-B-A-C chorus false positives).
pub fn analyze_sid_structure(
    bytes: &[u8],
    subtune: Option<usize>,
    ntsc_override: Option<bool>,
    max_scan_sec: f64,
) -> Result<SidStructureReport, SidParseError> {
    let header = parse_sid(bytes)?;
    let max_sub = header.songs.saturating_sub(1) as usize;
    let sub = subtune
        .unwrap_or_else(|| header.start_song.saturating_sub(1) as usize)
        .min(max_sub);
    let is_ntsc = ntsc_override.unwrap_or_else(|| header.clock.is_ntsc_default());
    let num_sids = header.num_sids.clamp(1, 3);

    let mut machine = C64Machine::new();
    machine.init_subtune(&header, sub, is_ntsc, &mut []);

    let frame_cycles: u32 = if is_ntsc { 263 * 65 } else { 312 * 63 };
    let clock_hz = if is_ntsc { NTSC_CLOCK_HZ } else { PAL_CLOCK_HZ };
    let frame_hz = clock_hz / frame_cycles as f64;
    let scan_limit_sec = if max_scan_sec.is_finite() {
        max_scan_sec.clamp(30.0, 480.0)
    } else {
        360.0
    };
    let max_frames = (scan_limit_sec * frame_hz).round() as usize;
    let silence_frames = (SILENCE_END_SEC * frame_hz).round() as usize;

    let mut hashes = Vec::with_capacity(max_frames);
    let mut had_audio = false;
    let mut last_active_frame = 0usize;
    let mut inactive_run = 0usize;
    let mut release_rem = [[0.0f64; 3]; 3];

    for frame in 0..max_frames {
        machine.sid_d418_writes = 0;
        machine.step_cycles(frame_cycles, None);

        let mut active = is_frame_active(&machine.sid_shadow_regs, num_sids, machine.sid_d418_writes);
        let mut release_ringing = false;
        for c in 0..num_sids {
            let vol = machine.sid_shadow_regs[c][24] & 0x0F;
            for v in 0..3 {
                let base = v * 7;
                let ctrl = machine.sid_shadow_regs[c][base + 4];
                if vol == 0 {
                    release_rem[c][v] = 0.0;
                } else if (ctrl & 0x01) != 0 && (ctrl & 0xF0) != 0 {
                    let sr = machine.sid_shadow_regs[c][base + 6];
                    let rel_nibble = (sr & 0x0F) as usize;
                    // Decay/release tail is still audible while the hardware envelope drains.
                    release_rem[c][v] = SID_RELEASE_SEC[rel_nibble] * frame_hz;
                } else if release_rem[c][v] > 0.0 {
                    release_rem[c][v] = (release_rem[c][v] - 1.0).max(0.0);
                    if release_rem[c][v] > 0.0 && (ctrl & 0xF0) != 0 {
                        release_ringing = true;
                    }
                }
            }
        }
        if !active && release_ringing {
            active = true;
        }
        if active {
            had_audio = true;
            last_active_frame = frame;
            inactive_run = 0;
        } else if had_audio {
            inactive_run += 1;
            if inactive_run >= silence_frames {
                let dur = ((last_active_frame as f64 / frame_hz) + SILENCE_TAIL_SEC).max(2.0);
                return Ok(SidStructureReport {
                    kind: SidEndKind::Silence,
                    duration_sec: dur,
                    loop_start_sec: 0.0,
                    loop_end_sec: 0.0,
                    scanned_sec: (frame + 1) as f64 / frame_hz,
                });
            }
        }

        hashes.push(frame_hash(
            &machine.sid_shadow_regs,
            num_sids,
            machine.sid_d418_writes,
        ));
    }

    let scanned_sec = hashes.len() as f64 / frame_hz;
    if !had_audio || hashes.len() < (MIN_SCAN_FOR_LOOP_SEC * frame_hz).round() as usize {
        return Ok(SidStructureReport {
            kind: SidEndKind::Fallback,
            duration_sec: FALLBACK_DURATION_SEC,
            loop_start_sec: 0.0,
            loop_end_sec: 0.0,
            scanned_sec,
        });
    }

    let t_len = hashes.len();
    let min_loop_frames = (MIN_LOOP_PERIOD_SEC * frame_hz).round() as usize;
    let min_verify_frames = (MIN_VERIFY_SEC * frame_hz).round() as usize;
    let tail_check_max = (2.0 * frame_hz).round() as usize;

    if t_len <= min_loop_frames + ANCHOR_LEN {
        return Ok(SidStructureReport {
            kind: SidEndKind::Fallback,
            duration_sec: FALLBACK_DURATION_SEC,
            loop_start_sec: 0.0,
            loop_end_sec: 0.0,
            scanned_sec,
        });
    }

    let tail_anchor = &hashes[t_len - ANCHOR_LEN..t_len];
    let max_period = t_len / 2;
    let mut candidates = Vec::new();
    let mut pos = t_len - min_loop_frames - ANCHOR_LEN;
    loop {
        let p = (t_len - ANCHOR_LEN) - pos;
        if p > max_period {
            break;
        }
        if &hashes[pos..pos + ANCHOR_LEN] == tail_anchor {
            candidates.push(p);
            if candidates.len() >= MAX_CANDIDATES {
                break;
            }
        }
        if pos == 0 {
            break;
        }
        pos -= 1;
    }

    for p in candidates {
        let verify_len = p.max(min_verify_frames).min(t_len - p);
        let start = t_len - verify_len;
        let mut matches = 0usize;
        for t in start..t_len {
            if hashes[t] == hashes[t - p] {
                matches += 1;
            }
        }
        if matches * 100 < verify_len * 98 {
            continue;
        }

        let tail_check = p.min(tail_check_max);
        let mut tail_matches = 0usize;
        for t in (t_len - tail_check)..t_len {
            if hashes[t] == hashes[t - p] {
                tail_matches += 1;
            }
        }
        if tail_matches * 100 < tail_check * 98 {
            continue;
        }

        // Reject stuck-note drones with fewer than 4 distinct frame states.
        let mut distinct = HashSet::with_capacity(8);
        for &h in &hashes[t_len - p..t_len] {
            distinct.insert(h);
            if distinct.len() >= 4 {
                break;
            }
        }
        if distinct.len() < 4 {
            continue;
        }

        // Walk backward to locate exact loop start with a 4-frame mismatch window.
        let mut t = t_len - 1;
        let mut recent_mismatches = [false; 4];
        let mut ring_idx = 0usize;
        let mut break_t = p;
        let mut broke = false;
        while t >= p {
            let mm = hashes[t] != hashes[t - p];
            recent_mismatches[ring_idx] = mm;
            ring_idx = (ring_idx + 1) & 3;
            let mm_count = recent_mismatches.iter().filter(|&&x| x).count();
            if mm_count >= 2 {
                break_t = t;
                broke = true;
                break;
            }
            if t == p {
                break;
            }
            t -= 1;
        }

        let mut t_first = if broke { break_t.saturating_add(1) } else { p };
        while t_first < t_len && hashes[t_first] != hashes[t_first - p] {
            t_first += 1;
        }
        let loop_start_frame = t_first.saturating_sub(p);
        let loop_start_sec = loop_start_frame as f64 / frame_hz;
        let period_sec = p as f64 / frame_hz;
        let loop_end_sec = (loop_start_frame + p) as f64 / frame_hz;
        let duration_sec = if period_sec < SHORT_LOOP_DOUBLE_SEC {
            (loop_start_sec + 2.0 * period_sec).max(2.0)
        } else {
            loop_end_sec.max(2.0)
        };

        return Ok(SidStructureReport {
            kind: SidEndKind::Loop,
            duration_sec,
            loop_start_sec,
            loop_end_sec,
            scanned_sec,
        });
    }

    Ok(SidStructureReport {
        kind: SidEndKind::Fallback,
        duration_sec: FALLBACK_DURATION_SEC,
        loop_start_sec: 0.0,
        loop_end_sec: 0.0,
        scanned_sec,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn build_test_psid(load_addr: u16, init_addr: u16, play_addr: u16, payload: &[u8]) -> Vec<u8> {
        let mut buf = vec![0u8; 0x7C];
        buf[0..4].copy_from_slice(b"PSID");
        buf[4..6].copy_from_slice(&2u16.to_be_bytes());
        buf[6..8].copy_from_slice(&0x7Cu16.to_be_bytes());
        buf[8..10].copy_from_slice(&load_addr.to_be_bytes());
        buf[10..12].copy_from_slice(&init_addr.to_be_bytes());
        buf[12..14].copy_from_slice(&play_addr.to_be_bytes());
        buf[14..16].copy_from_slice(&1u16.to_be_bytes());
        buf[16..18].copy_from_slice(&1u16.to_be_bytes());
        buf.extend_from_slice(payload);
        buf
    }

    #[test]
    fn detects_silence_end_on_non_looping_psid() {
        // Play routine plays a note for 125 frames (2.5s @ 50Hz), then gates off & sets vol=0.
        // Code at $1000:
        // init ($1000): LDA #$0F; STA $D418; LDA #$11; STA $D404; LDA #$00; STA $02; STA $03; RTS
        // play ($1010): INC $02; LDA $02; CMP #125; BCS quiet; STA $D401; RTS
        // quiet:        LDA #$00; STA $D404; STA $D418; RTS
        let mut code = vec![0u8; 0x30];
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0x11, 0x8D, 0x04, 0xD4,
            0xA9, 0x00, 0x85, 0x02,
            0x60,
        ];
        code[..init.len()].copy_from_slice(&init);
        let play = [
            0xE6, 0x02, // INC $02
            0xA5, 0x02, // LDA $02
            0xC9, 125,  // CMP #125
            0xB0, 0x04, // BCS +4 (quiet)
            0x8D, 0x01, 0xD4, // STA $D401
            0x60, // RTS
            0xA9, 0x00, 0x8D, 0x04, 0xD4, 0x8D, 0x18, 0xD4, 0x60,
        ];
        code[0x10..0x10 + play.len()].copy_from_slice(&play);

        let sid = build_test_psid(0x1000, 0x1000, 0x1010, &code);
        let report = analyze_sid_structure(&sid, Some(0), Some(false), 60.0).unwrap();
        assert_eq!(report.kind, SidEndKind::Silence);
        assert!(
            (report.duration_sec - 4.0).abs() < 0.8,
            "unexpected silence duration: {}",
            report.duration_sec
        );
    }

    #[test]
    fn detects_true_loop_without_abac_false_positive() {
        // Structure (1 step = 25 frames = 0.5s, step index in $02, table at $1040):
        // Intro (4 steps = 2s): [0x10, 0x11, 0x12, 0x13]
        // Loop  (24 steps = 12s): A (6) + B (6) + A (6) + C (6) -> wraps to step 4!
        let mut table = Vec::new();
        table.extend_from_slice(&[0x05, 0x06, 0x07, 0x08]); // Intro
        let a = [0x10, 0x12, 0x14, 0x16, 0x18, 0x1A];
        let b = [0x20, 0x22, 0x24, 0x26, 0x28, 0x2A];
        let c = [0x30, 0x33, 0x36, 0x39, 0x3C, 0x3F];
        table.extend_from_slice(&a);
        table.extend_from_slice(&b);
        table.extend_from_slice(&a);
        table.extend_from_slice(&c);
        assert_eq!(table.len(), 28);

        let mut code = vec![0u8; 0x80];
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0x11, 0x8D, 0x04, 0xD4,
            0xA9, 0x00, 0x85, 0x02, 0x85, 0x03,
            0x60,
        ];
        code[..init.len()].copy_from_slice(&init);
        // play ($1020): index $02 into table at $1040 -> $D401, advance sub-counter $03 mod 25
        let play = [
            0xA6, 0x02,             // LDX $02
            0xBD, 0x50, 0x10,       // LDA $1050,X
            0x8D, 0x01, 0xD4,       // STA $D401
            0xA5, 0x03,             // LDA $03
            0x8D, 0x00, 0xD4,       // STA $D400 (vary every frame)
            0xE6, 0x03,             // INC $03
            0xA5, 0x03,             // LDA $03
            0xC9, 25,               // CMP #25
            0x90, 0x10,             // BCC done (+16 to offset 37)
            0xA9, 0x00, 0x85, 0x03, // sub = 0
            0xE6, 0x02,             // INC $02
            0xA5, 0x02,             // LDA $02
            0xC9, 28,               // CMP #28
            0x90, 0x04,             // BCC done
            0xA9, 0x04, 0x85, 0x02, // loop back to step 4 (Intro end)
            0x60,                   // done: RTS
        ];
        code[0x20..0x20 + play.len()].copy_from_slice(&play);
        code[0x50..0x50 + table.len()].copy_from_slice(&table);

        let sid = build_test_psid(0x1000, 0x1000, 0x1020, &code);
        let report = analyze_sid_structure(&sid, Some(0), Some(false), 60.0).unwrap();
        assert_eq!(report.kind, SidEndKind::Loop);
        assert!(
            (report.loop_start_sec - 2.0).abs() < 0.25,
            "expected loop_start ~2.0s, got {}",
            report.loop_start_sec
        );
        let period = report.loop_end_sec - report.loop_start_sec;
        assert!(
            (period - 12.0).abs() < 0.25,
            "expected full A-B-A-C period ~12.0s, got {}",
            period
        );
    }

    #[test]
    fn falls_back_on_non_repeating_prng_psid() {
        // 16-bit LFSR in $02/$03 updates $D400/$D401 every frame (never repeats in 45s).
        let mut code = vec![0u8; 0x40];
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4,
            0xA9, 0x11, 0x8D, 0x04, 0xD4,
            0xA9, 0x01, 0x85, 0x02,
            0xA9, 0xAC, 0x85, 0x03,
            0x60,
        ];
        code[..init.len()].copy_from_slice(&init);
        let play = [
            0xA5, 0x02,       // LDA $02
            0x0A,             // ASL A
            0x26, 0x03,       // ROL $03
            0x90, 0x02,       // BCC no_xor
            0x49, 0x2D,       // EOR #$2D
            0x85, 0x02,       // STA $02
            0x8D, 0x00, 0xD4, // STA $D400
            0xA5, 0x03,       // LDA $03
            0x8D, 0x01, 0xD4, // STA $D401
            0x60,
        ];
        code[0x20..0x20 + play.len()].copy_from_slice(&play);

        let sid = build_test_psid(0x1000, 0x1000, 0x1020, &code);
        let report = analyze_sid_structure(&sid, Some(0), Some(false), 45.0).unwrap();
        assert_eq!(report.kind, SidEndKind::Fallback);
        assert_eq!(report.duration_sec, FALLBACK_DURATION_SEC);
    }

    #[test]
    fn ignores_long_release_tail_without_false_silence_end() {
        // Note plays 1.0s with R=0xE (15s hardware release) and vol=15, gates off for 6.0s
        // (would previously trigger SILENCE_END_SEC=4.0), then re-triggers with R=0x0 and stops
        // cleanly by setting vol=0 at 10.0s.
        let mut code = vec![0u8; 0x70];
        let init = [
            0xA9, 0x0F, 0x8D, 0x18, 0xD4, // vol = 15
            0xA9, 0xAE, 0x8D, 0x06, 0xD4, // SR = 0xAE (long 15s release)
            0xA9, 0x41, 0x8D, 0x04, 0xD4, // pulse + gate on
            0xA9, 0x00, 0x85, 0x02, 0x85, 0x03, // 16-bit frame counter in $02/$03
            0x60,
        ];
        code[..init.len()].copy_from_slice(&init);
        // play ($1020): increment 16-bit counter ($02 lo, $03 hi)
        // t == 50  (1.0s): gate off ($40) -> 15s release rings while vol stays 15
        // t == 350 (7.0s): gate on ($41)
        // t == 450 (9.0s): gate off ($00), vol=0 -> true silence end
        let play = [
            0xE6, 0x02, 0xD0, 0x02, 0xE6, 0x03, // +0..+5: inc 16-bit counter
            0xA5, 0x03, 0xC9, 0x00, 0xD0, 0x0B, // +6..+11: if hi != 0 -> +23
            0xA5, 0x02, 0xC9, 50,   0xD0, 0x05, // +12..+17: if lo != 50 -> +23
            0xA9, 0x40, 0x8D, 0x04, 0xD4,       // +18..+22: gate off (keep waveform/vol)
            0xA5, 0x03, 0xC9, 0x01, 0xD0, 0x19, // +23..+28: if hi != 1 -> +54
            0xA5, 0x02, 0xC9, 94,   0xD0, 0x05, // +29..+34: if lo != 94 (350) -> +40
            0xA9, 0x41, 0x8D, 0x04, 0xD4,       // +35..+39: re-trigger
            0xA5, 0x02, 0xC9, 194,  0xD0, 0x08, // +40..+45: if lo != 194 (450) -> +54
            0xA9, 0x00, 0x8D, 0x04, 0xD4,       // +46..+50: gate off + waveform off
            0x8D, 0x18, 0xD4,                   // +51..+53: vol = 0
            0x60,                               // +54: rts
        ];
        code[0x20..0x20 + play.len()].copy_from_slice(&play);

        let sid = build_test_psid(0x1000, 0x1000, 0x1020, &code);
        let report = analyze_sid_structure(&sid, Some(0), Some(false), 60.0).unwrap();
        assert_eq!(report.kind, SidEndKind::Silence);
        assert!(
            report.duration_sec > 9.0,
            "ambient release tail caused premature silence cutoff at {:.3}s",
            report.duration_sec
        );
    }
}
