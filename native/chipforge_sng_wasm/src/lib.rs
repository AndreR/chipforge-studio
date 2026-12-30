use chipforge_sid_core::loudness::analyze_sng_loudness as core_analyze_sng_loudness;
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

fn metadata_to_json(song: &ParsedSngSong) -> String {
    let mut out = String::with_capacity(256);
    out.push('{');
    out.push_str("\"title\":");
    push_json_escaped(&mut out, &song.title);
    out.push_str(",\"author\":");
    push_json_escaped(&mut out, &song.author);
    out.push_str(",\"copyright\":");
    push_json_escaped(&mut out, &song.copyright);
    let _ = write!(
        out,
        ",\"numSids\":{},\"subtuneCount\":{},\"subtuneIndex\":{},\"detectedMultispeed\":{},\"isNtsc\":{},\"totalRows\":{},\"loopRow\":{},\"barRows\":{},\"initialTempoTicks\":{},\"durationSec\":{:.4},\"estimatedBpm\":{:.2}",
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

#[wasm_bindgen]
pub struct WasmSngPlayer {
    inner: SngPlayer,
}

#[wasm_bindgen]
impl WasmSngPlayer {
    #[wasm_bindgen(constructor)]
    pub fn new(sample_rate: u32) -> Self {
        Self {
            inner: SngPlayer::new(sample_rate),
        }
    }

    pub fn load_sng(&mut self, bytes: &[u8], subtune: usize) -> Result<String, JsValue> {
        self.inner
            .load_sng(bytes, subtune)
            .map(metadata_to_json)
            .map_err(|e| JsValue::from_str(&e.to_string()))
    }

    pub fn set_subtune(&mut self, subtune: usize) -> Result<String, JsValue> {
        self.inner
            .set_subtune(subtune)
            .map(metadata_to_json)
            .map_err(|e| JsValue::from_str(&e.to_string()))
    }

    /// Renders stereo audio into caller-owned slices with zero heap allocations.
    /// Returns `true` while playing, `false` when finished (loop disabled).
    pub fn render(&mut self, out_l: &mut [f32], out_r: &mut [f32]) -> bool {
        self.inner.render(out_l, out_r)
    }

    pub fn seek_row(&mut self, row: usize) {
        self.inner.seek_row(row);
    }

    pub fn set_loop(&mut self, enabled: bool, start_row: usize, end_row: usize) {
        self.inner.set_loop(enabled, start_row, end_row);
    }

    pub fn set_chip_is_6581(&mut self, chip_idx: usize, is_6581: bool) {
        self.inner.set_chip_is_6581(chip_idx, is_6581);
    }

    pub fn set_ntsc(&mut self, is_ntsc: bool) {
        self.inner.set_ntsc(is_ntsc);
    }

    /// Pass `< 0` for auto-detected multispeed.
    pub fn set_multispeed(&mut self, ms: i32) {
        self.inner.set_multispeed(ms);
    }

    pub fn set_stereo_mode(&mut self, mode: u8) {
        self.inner.set_stereo_mode(mode);
    }

    pub fn set_mute_mask(&mut self, mask: u16) {
        self.inner.set_mute_mask(mask);
    }

    /// Copies the 25 SID hardware registers (`$D400`–`$D418`) for `chip_idx` into `out`.
    pub fn get_chip_regs(&self, chip_idx: usize, out: &mut [u8]) {
        self.inner.copy_chip_regs(chip_idx, out);
    }

    /// Copies chronological pre-filter waveform samples for `voice_idx` into `out`.
    pub fn get_voice_scope(&self, voice_idx: usize, out: &mut [f32]) {
        self.inner.copy_voice_scope(voice_idx, out);
    }

    /// Copies chronological post-filter chip output (`SID n BUS`) into `out`.
    pub fn get_chip_bus_scope(&self, chip_idx: usize, out: &mut [f32]) {
        self.inner.copy_chip_bus_scope(chip_idx, out);
    }

    /// Writes the active GT2 instrument number of each voice into `out` (`0` = none).
    pub fn get_voice_insts(&self, out: &mut [u8]) {
        for (v, dst) in out.iter_mut().enumerate() {
            *dst = self.inner.voice_active_inst(v);
        }
    }

    /// Writes the active GT2 pattern ID (`0xFF` = none) of each voice into `out`.
    pub fn get_voice_pats(&self, out: &mut [u8]) {
        for (v, dst) in out.iter_mut().enumerate() {
            *dst = self.inner.voice_pattern_id(v);
        }
    }

    /// Live filter cutoff in Hz for `chip_idx` (model-specific curve).
    pub fn get_chip_cutoff_hz(&self, chip_idx: usize) -> f64 {
        self.inner.chip_cutoff_hz(chip_idx)
    }

    /// Row start times in seconds (`len = total_rows + 1`, last entry = end of song).
    pub fn get_row_start_secs(&self, out: &mut [f32]) {
        self.inner.copy_row_start_secs(out);
    }

    /// Flat piano roll buffer: `[note_count, notes(6*N), curves(2*P)]` including GT2 `1xx`/`2xx`/`3xx` pitch curves.
    pub fn get_piano_roll_data(&self) -> Vec<f32> {
        self.inner.piano_roll_data()
    }

    pub fn get_playhead_row(&self) -> usize {
        self.inner.playhead_row()
    }

    pub fn get_playhead_sec(&self) -> f64 {
        self.inner.playhead_sec()
    }

    pub fn get_num_sids(&self) -> usize {
        self.inner.num_sids()
    }

    pub fn get_total_rows(&self) -> usize {
        self.inner.total_rows()
    }
}

/// Offline BS.1770 LUFS + peak scan returning JSON `{"lufs":...,"peakDb":...,"gainDb":...,"durationSec":...}`.
/// Pass `ms_override < 0` for auto multispeed and `ntsc_override < 0` for song-default clock.
#[wasm_bindgen]
pub fn analyze_sng_loudness(
    bytes: &[u8],
    subtune: usize,
    chip_is_6581_mask: u8,
    ms_override: i32,
    ntsc_override: i8,
    stereo_mode: u8,
) -> Result<String, JsValue> {
    let chips = [
        (chip_is_6581_mask & 1) != 0,
        (chip_is_6581_mask & 2) != 0,
        (chip_is_6581_mask & 4) != 0,
    ];
    let ms = if ms_override < 0 { None } else { Some(ms_override) };
    let ntsc = if ntsc_override < 0 { None } else { Some(ntsc_override > 0) };
    let r = core_analyze_sng_loudness(bytes, subtune, chips, ms, ntsc, stereo_mode)
        .map_err(|e| JsValue::from_str(&e.to_string()))?;
    Ok(format!(
        "{{\"lufs\":{:.2},\"peakDb\":{:.2},\"gainDb\":{:.2},\"durationSec\":{:.2}}}",
        r.lufs, r.peak_db, r.gain_db, r.duration_sec
    ))
}
