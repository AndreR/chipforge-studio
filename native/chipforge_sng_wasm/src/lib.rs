use chipforge_sid_core::loudness::{analyze_sid_loudness, analyze_sng_loudness};
use chipforge_sid_core::sid_length::analyze_sid_structure;
use chipforge_sid_core::sid_parser::{is_sid_magic, ParsedSidHeader};
use chipforge_sid_core::sid_player::SidPlayer;
use chipforge_sid_core::sng_parser::ParsedSngSong;
use chipforge_sid_core::sng_player::SngPlayer;
use std::fmt::Write;
use wasm_bindgen::prelude::*;

fn push_json_escaped(out: &mut String, s: &str) {
    out.push('"');
    for ch in s.chars() {
        match ch {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => {
                let _ = write!(out, "\\u{:04x}", c as u32);
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

fn sng_metadata_to_json(song: &ParsedSngSong) -> String {
    let mut out = String::with_capacity(320);
    out.push('{');
    out.push_str("\"isSid\":false,\"format\":\"sng\",\"formatVersion\":0,\"title\":");
    push_json_escaped(&mut out, &song.title);
    out.push_str(",\"author\":");
    push_json_escaped(&mut out, &song.author);
    out.push_str(",\"copyright\":");
    push_json_escaped(&mut out, &song.copyright);
    let _ = write!(
        out,
        ",\"numSids\":{},\"subtuneCount\":{},\"subtuneIndex\":{},\"detectedMultispeed\":{},\"isNtsc\":{},\"totalRows\":{},\"loopRow\":{},\"barRows\":{},\"initialTempoTicks\":{},\"durationSec\":{:.4},\"estimatedBpm\":{:.2},\"effectiveHz\":0,\"md5\":\"\",\"sidAddresses\":[54272,54304,54336],\"chipModels6581\":[false,false,false]",
        song.num_sids,
        song.subtune_count,
        song.subtune_index,
        song.detected_multispeed,
        song.is_ntsc,
        song.total_rows,
        song.loop_row,
        song.bar_rows,
        song.initial_tempo_ticks,
        song.duration_sec,
        song.estimated_bpm,
    );
    out.push_str(",\"instruments\":[");
    for (i, name) in song.instrument_names.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        push_json_escaped(&mut out, name);
    }
    out.push_str("]}");
    out
}

fn sid_metadata_to_json(
    hdr: &ParsedSidHeader,
    subtune: usize,
    is_ntsc: bool,
    chip_6581: [bool; 3],
    duration_sec: f64,
    effective_hz: f32,
) -> String {
    let mut out = String::with_capacity(384);
    out.push_str("{\"isSid\":true,\"format\":\"");
    out.push_str(hdr.format.as_str());
    let _ = write!(out, "\",\"formatVersion\":{},\"title\":", hdr.version);
    push_json_escaped(&mut out, &hdr.title);
    out.push_str(",\"author\":");
    push_json_escaped(&mut out, &hdr.author);
    out.push_str(",\"copyright\":");
    push_json_escaped(&mut out, &hdr.released);
    let _ = write!(
        out,
        ",\"numSids\":{},\"subtuneCount\":{},\"subtuneIndex\":{},\"detectedMultispeed\":1,\"isNtsc\":{},\"totalRows\":0,\"loopRow\":0,\"barRows\":16,\"initialTempoTicks\":0,\"durationSec\":{:.4},\"estimatedBpm\":0,\"effectiveHz\":{:.2},\"md5\":",
        hdr.num_sids,
        hdr.songs,
        subtune,
        is_ntsc,
        duration_sec,
        effective_hz,
    );
    push_json_escaped(&mut out, &hdr.md5);
    let _ = write!(
        out,
        ",\"sidAddresses\":[{},{},{}],\"chipModels6581\":[{},{},{}],\"instruments\":[]}}",
        hdr.sid_addresses[0],
        hdr.sid_addresses[1],
        hdr.sid_addresses[2],
        chip_6581[0],
        chip_6581[1],
        chip_6581[2],
    );
    out
}

enum ActivePlayer {
    Sng(SngPlayer),
    Sid(SidPlayer),
}

#[wasm_bindgen]
pub struct WasmSngPlayer {
    sample_rate: u32,
    stereo_mode: u8,
    inner: ActivePlayer,
}

#[wasm_bindgen]
impl WasmSngPlayer {
    #[wasm_bindgen(constructor)]
    pub fn new(sample_rate: u32) -> Self {
        Self {
            sample_rate,
            stereo_mode: 2,
            inner: ActivePlayer::Sng(SngPlayer::new(sample_rate)),
        }
    }

    /// Loads either a `.sid` (PSID/RSID) or `.sng` (GTS3–GTS5) song by magic bytes.
    /// Pass `subtune < 0` to use the file's default start song (`startSong - 1` for `.sid`, `0` for `.sng`).
    pub fn load_song(&mut self, bytes: &[u8], subtune: i32) -> Result<String, JsValue> {
        if is_sid_magic(bytes) {
            let mut player = SidPlayer::new(self.sample_rate);
            player.set_stereo_mode(self.stereo_mode);
            let sub = if subtune < 0 {
                None
            } else {
                Some(subtune as usize)
            };
            player
                .load_sid(bytes, sub)
                .map_err(|e| JsValue::from_str(&e.to_string()))?;
            let hdr = player.header().expect("header present");
            let json = sid_metadata_to_json(
                hdr,
                player.subtune_index(),
                player.is_ntsc(),
                player.chip_is_6581(),
                player.duration_sec(),
                player.effective_hz(),
            );
            self.inner = ActivePlayer::Sid(player);
            Ok(json)
        } else {
            let mut player = SngPlayer::new(self.sample_rate);
            player.set_stereo_mode(self.stereo_mode);
            let sub = subtune.max(0) as usize;
            let song = player
                .load_sng(bytes, sub)
                .map_err(|e| JsValue::from_str(&e.to_string()))?;
            let json = sng_metadata_to_json(song);
            self.inner = ActivePlayer::Sng(player);
            Ok(json)
        }
    }

    pub fn set_subtune(&mut self, subtune: usize) -> Result<String, JsValue> {
        match &mut self.inner {
            ActivePlayer::Sng(p) => p
                .set_subtune(subtune)
                .map(sng_metadata_to_json)
                .map_err(|e| JsValue::from_str(&e.to_string())),
            ActivePlayer::Sid(p) => {
                p.set_subtune(subtune)
                    .map_err(|e| JsValue::from_str(&e.to_string()))?;
                let hdr = p.header().expect("header present");
                Ok(sid_metadata_to_json(
                    hdr,
                    p.subtune_index(),
                    p.is_ntsc(),
                    p.chip_is_6581(),
                    p.duration_sec(),
                    p.effective_hz(),
                ))
            }
        }
    }

    /// Renders stereo audio into caller-owned slices with zero heap allocations.
    /// Returns `true` while playing, `false` when finished (loop disabled).
    pub fn render(&mut self, out_l: &mut [f32], out_r: &mut [f32]) -> bool {
        match &mut self.inner {
            ActivePlayer::Sng(p) => p.render(out_l, out_r),
            ActivePlayer::Sid(p) => p.render(out_l, out_r),
        }
    }

    pub fn seek_row(&mut self, row: usize) {
        if let ActivePlayer::Sng(p) = &mut self.inner {
            p.seek_row(row);
        }
    }

    pub fn seek_sec(&mut self, sec: f64) {
        if let ActivePlayer::Sid(p) = &mut self.inner {
            p.seek_sec(sec);
        }
    }

    pub fn set_loop(&mut self, enabled: bool, start_row: usize, end_row: usize) {
        if let ActivePlayer::Sng(p) = &mut self.inner {
            p.set_loop(enabled, start_row, end_row);
        }
    }

    pub fn set_loop_sec(&mut self, enabled: bool, start_sec: f64, end_sec: f64) {
        if let ActivePlayer::Sid(p) = &mut self.inner {
            p.set_loop_sec(enabled, start_sec, end_sec);
        }
    }

    pub fn set_duration_sec(&mut self, sec: f64) {
        if let ActivePlayer::Sid(p) = &mut self.inner {
            p.set_duration_sec(sec);
        }
    }

    pub fn set_chip_is_6581(&mut self, chip_idx: usize, is_6581: bool) {
        match &mut self.inner {
            ActivePlayer::Sng(p) => p.set_chip_is_6581(chip_idx, is_6581),
            ActivePlayer::Sid(p) => p.set_chip_is_6581(chip_idx, is_6581),
        }
    }

    pub fn set_ntsc(&mut self, is_ntsc: bool) {
        match &mut self.inner {
            ActivePlayer::Sng(p) => p.set_ntsc(is_ntsc),
            ActivePlayer::Sid(p) => p.set_ntsc(is_ntsc),
        }
    }

    /// Pass `< 0` for auto-detected multispeed (no-op for `.sid`, which derives timing from C64 code).
    pub fn set_multispeed(&mut self, ms: i32) {
        if let ActivePlayer::Sng(p) = &mut self.inner {
            p.set_multispeed(ms);
        }
    }

    pub fn set_stereo_mode(&mut self, mode: u8) {
        self.stereo_mode = mode;
        match &mut self.inner {
            ActivePlayer::Sng(p) => p.set_stereo_mode(mode),
            ActivePlayer::Sid(p) => p.set_stereo_mode(mode),
        }
    }

    pub fn set_mute_mask(&mut self, mask: u16) {
        match &mut self.inner {
            ActivePlayer::Sng(p) => p.set_mute_mask(mask),
            ActivePlayer::Sid(p) => p.set_mute_mask(mask),
        }
    }

    /// Copies the 25 SID hardware registers (`$D400`–`$D418`) for `chip_idx` into `out`.
    pub fn get_chip_regs(&self, chip_idx: usize, out: &mut [u8]) {
        match &self.inner {
            ActivePlayer::Sng(p) => p.copy_chip_regs(chip_idx, out),
            ActivePlayer::Sid(p) => p.copy_chip_regs(chip_idx, out),
        }
    }

    /// Copies chronological pre-filter waveform samples for `voice_idx` into `out`.
    pub fn get_voice_scope(&self, voice_idx: usize, out: &mut [f32]) {
        match &self.inner {
            ActivePlayer::Sng(p) => p.copy_voice_scope(voice_idx, out),
            ActivePlayer::Sid(p) => p.copy_voice_scope(voice_idx, out),
        }
    }

    /// Copies chronological post-filter chip output (`SID n BUS`) into `out`.
    pub fn get_chip_bus_scope(&self, chip_idx: usize, out: &mut [f32]) {
        match &self.inner {
            ActivePlayer::Sng(p) => p.copy_chip_bus_scope(chip_idx, out),
            ActivePlayer::Sid(p) => p.copy_chip_bus_scope(chip_idx, out),
        }
    }

    /// Writes the active GT2 instrument number of each voice into `out` (`0` = none / `.sid`).
    pub fn get_voice_insts(&self, out: &mut [u8]) {
        match &self.inner {
            ActivePlayer::Sng(p) => {
                for (v, dst) in out.iter_mut().enumerate() {
                    *dst = p.voice_active_inst(v);
                }
            }
            ActivePlayer::Sid(_) => out.fill(0),
        }
    }

    /// Writes the active GT2 pattern ID (`0xFF` = none / `.sid`) of each voice into `out`.
    pub fn get_voice_pats(&self, out: &mut [u8]) {
        match &self.inner {
            ActivePlayer::Sng(p) => {
                for (v, dst) in out.iter_mut().enumerate() {
                    *dst = p.voice_pattern_id(v);
                }
            }
            ActivePlayer::Sid(_) => out.fill(0xFF),
        }
    }

    /// Live filter cutoff in Hz for `chip_idx` (model-specific curve).
    pub fn get_chip_cutoff_hz(&self, chip_idx: usize) -> f64 {
        match &self.inner {
            ActivePlayer::Sng(p) => p.chip_cutoff_hz(chip_idx),
            ActivePlayer::Sid(p) => p.chip_cutoff_hz(chip_idx),
        }
    }

    /// Row start times in seconds (`len = total_rows + 1`, empty for `.sid`).
    pub fn get_row_start_secs(&self, out: &mut [f32]) {
        match &self.inner {
            ActivePlayer::Sng(p) => p.copy_row_start_secs(out),
            ActivePlayer::Sid(_) => out.fill(0.0),
        }
    }

    /// Flat piano roll buffer: `[note_count, notes(6*N), curves(2*P)]` (empty for `.sid`).
    pub fn get_piano_roll_data(&self) -> Vec<f32> {
        match &self.inner {
            ActivePlayer::Sng(p) => p.piano_roll_data(),
            ActivePlayer::Sid(_) => Vec::new(),
        }
    }

    pub fn get_playhead_row(&self) -> usize {
        match &self.inner {
            ActivePlayer::Sng(p) => p.playhead_row(),
            ActivePlayer::Sid(_) => 0,
        }
    }

    pub fn get_playhead_sec(&self) -> f64 {
        match &self.inner {
            ActivePlayer::Sng(p) => p.playhead_sec(),
            ActivePlayer::Sid(p) => p.playhead_sec(),
        }
    }

    pub fn get_frame_count(&self) -> u32 {
        match &self.inner {
            ActivePlayer::Sng(_) => 0,
            ActivePlayer::Sid(p) => p.frame_count(),
        }
    }

    pub fn get_effective_hz(&self) -> f32 {
        match &self.inner {
            ActivePlayer::Sng(_) => 0.0,
            ActivePlayer::Sid(p) => p.effective_hz(),
        }
    }

    pub fn get_num_sids(&self) -> usize {
        match &self.inner {
            ActivePlayer::Sng(p) => p.num_sids(),
            ActivePlayer::Sid(p) => p.num_sids(),
        }
    }

    pub fn get_total_rows(&self) -> usize {
        match &self.inner {
            ActivePlayer::Sng(p) => p.total_rows(),
            ActivePlayer::Sid(_) => 0,
        }
    }
}

/// Offline BS.1770 LUFS + peak scan for either `.sng` or `.sid`, returning JSON
/// `{"lufs":...,"peakDb":...,"gainDb":...,"durationSec":...}`.
/// Pass `ms_override < 0` for auto multispeed and `ntsc_override < 0` for song-default clock.
#[wasm_bindgen]
pub fn analyze_song_loudness(
    bytes: &[u8],
    subtune: usize,
    chip_is_6581_mask: u8,
    ms_override: i32,
    ntsc_override: i8,
    stereo_mode: u8,
    duration_sec: f64,
) -> Result<String, JsValue> {
    let chips = [
        (chip_is_6581_mask & 1) != 0,
        (chip_is_6581_mask & 2) != 0,
        (chip_is_6581_mask & 4) != 0,
    ];
    let ms = if ms_override < 0 { None } else { Some(ms_override) };
    let ntsc = if ntsc_override < 0 { None } else { Some(ntsc_override > 0) };
    let r = if is_sid_magic(bytes) {
        analyze_sid_loudness(bytes, subtune, chips, ntsc, stereo_mode, duration_sec)
            .map_err(|e| JsValue::from_str(&e.to_string()))?
    } else {
        analyze_sng_loudness(bytes, subtune, chips, ms, ntsc, stereo_mode)
            .map_err(|e| JsValue::from_str(&e.to_string()))?
    };
    Ok(format!(
        "{{\"lufs\":{:.2},\"peakDb\":{:.2},\"gainDb\":{:.2},\"durationSec\":{:.2}}}",
        r.lufs, r.peak_db, r.gain_db, r.duration_sec
    ))
}

/// Fast CPU-only `.sid` structure analysis (silence end / verified loop), returning JSON
/// `{"kind":"loop"|"silence"|"fallback","durationSec":...,"loopStartSec":...,"loopEndSec":...,"scannedSec":...}`.
/// Pass `subtune < 0` for the file's default start song and `ntsc_override < 0` for song-default clock.
#[wasm_bindgen]
pub fn analyze_sid_structure_wasm(
    bytes: &[u8],
    subtune: i32,
    ntsc_override: i32,
    max_scan_sec: f64,
) -> Result<String, JsValue> {
    let sub = if subtune < 0 { None } else { Some(subtune as usize) };
    let ntsc = if ntsc_override < 0 {
        None
    } else {
        Some(ntsc_override > 0)
    };
    let r = analyze_sid_structure(bytes, sub, ntsc, max_scan_sec)
        .map_err(|e| JsValue::from_str(&e.to_string()))?;
    Ok(format!(
        "{{\"kind\":\"{}\",\"durationSec\":{:.3},\"loopStartSec\":{:.3},\"loopEndSec\":{:.3},\"scannedSec\":{:.3}}}",
        r.kind.as_str(),
        r.duration_sec,
        r.loop_start_sec,
        r.loop_end_sec,
        r.scanned_sec
    ))
}
