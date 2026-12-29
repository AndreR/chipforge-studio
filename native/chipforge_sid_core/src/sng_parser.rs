use crate::gt2_tables::{
    GT2_CMD_FUNK_TEMPO, GT2_CMD_SET_TEMPO, GT2_MAX_INSTRUMENTS, GT2_MAX_PATTERNS, GT2_MAX_SUBTUNES,
    GT2_NOTE_MAX, GT2_NOTE_MIN, GT2_NOTE_REST, NTSC_FPS, PAL_FPS,
};
use crate::sng_types::{NativeTrackerPreviewInst, NativeTrackerPreviewRow};

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SngParseError {
    TooSmall,
    UnsupportedMagic,
    InvalidSubtuneCount(u8),
    InvalidBody,
}

impl std::fmt::Display for SngParseError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::TooSmall => write!(f, "File is too small to be a valid GoatTracker .sng file."),
            Self::UnsupportedMagic => {
                write!(f, "Unsupported .sng magic (expected GTS3, GTS4, or GTS5).")
            }
            Self::InvalidSubtuneCount(n) => {
                write!(f, "Invalid subtune count {n} in .sng (expected 1..={GT2_MAX_SUBTUNES}).")
            }
            Self::InvalidBody => write!(
                f,
                "Could not parse GoatTracker .sng body (orderlists/instruments/tables/patterns)."
            ),
        }
    }
}

impl std::error::Error for SngParseError {}

#[derive(Clone, Debug)]
struct DecodedOrderEntry {
    pattern_id: usize,
    start_row: usize,
    pat_len: usize,
    repeat_count: usize,
    transpose: i32,
}

impl DecodedOrderEntry {
    fn total_rows(&self) -> usize {
        self.pat_len * self.repeat_count
    }

    fn end_row(&self) -> usize {
        self.start_row + self.total_rows()
    }
}

#[derive(Clone, Debug)]
struct ParsedBody {
    channels_per_subtune: usize,
    detected_multispeed: i32,
    has_gtultra_footer: bool,
    is_ntsc: bool,
    footer_channels: Option<u32>,
    all_orders: Vec<Vec<u8>>,
    instruments: Vec<NativeTrackerPreviewInst>,
    instrument_names: Vec<String>,
    wt_l: Vec<u8>,
    wt_r: Vec<u8>,
    pt_l: Vec<u8>,
    pt_r: Vec<u8>,
    ft_l: Vec<u8>,
    ft_r: Vec<u8>,
    st_l: Vec<u8>,
    st_r: Vec<u8>,
    patterns: Vec<Vec<NativeTrackerPreviewRow>>,
}

#[derive(Clone, Debug)]
pub struct ParsedSngSong {
    pub title: String,
    pub author: String,
    pub copyright: String,
    pub num_sids: usize,
    pub subtune_count: usize,
    pub subtune_index: usize,
    pub detected_multispeed: i32,
    pub is_ntsc: bool,
    pub initial_tempo_ticks: i32,
    pub instruments: Vec<NativeTrackerPreviewInst>,
    /// Trimmed 16-byte ASCII instrument names (index `i` = GT2 instrument `i + 1`).
    pub instrument_names: Vec<String>,
    pub wt_l: Vec<u8>,
    pub wt_r: Vec<u8>,
    pub pt_l: Vec<u8>,
    pub pt_r: Vec<u8>,
    pub ft_l: Vec<u8>,
    pub ft_r: Vec<u8>,
    pub st_l: Vec<u8>,
    pub st_r: Vec<u8>,
    /// Channel-major flat grid of length `(num_sids * 3) * total_rows`.
    pub rows: Vec<NativeTrackerPreviewRow>,
    /// Channel-major GT2 pattern ID per row (`0xFF` = none), length `(num_sids * 3) * total_rows`.
    pub row_patterns: Vec<u8>,
    pub total_rows: usize,
    pub row_times: Vec<f64>,
    pub loop_row: usize,
    pub duration_sec: f64,
    pub bar_rows: usize,
    pub estimated_bpm: f64,
}

fn read_fixed_ascii(data: &[u8], offset: usize, len: usize) -> String {
    let limit = data.len().min(offset.saturating_add(len));
    if offset >= limit {
        return String::new();
    }
    let slice = &data[offset..limit];
    let end = slice.iter().position(|&b| b == 0).unwrap_or(slice.len());
    let mut s = String::with_capacity(end);
    for &b in &slice[..end] {
        if b.is_ascii() {
            s.push(b as char);
        } else {
            s.push('?');
        }
    }
    s.trim().to_string()
}

fn is_pattern_empty(pattern: &[NativeTrackerPreviewRow]) -> bool {
    pattern
        .iter()
        .all(|r| r.note == GT2_NOTE_REST && r.inst == 0 && r.cmd == 0 && r.data == 0)
}

fn is_paired_triple_sid(
    all_orders: &[Vec<u8>],
    patterns: &[Vec<NativeTrackerPreviewRow>],
) -> bool {
    if all_orders.len() < 12 || !all_orders.len().is_multiple_of(12) {
        return false;
    }
    for base_ord in (0..all_orders.len()).step_by(12) {
        for ord in &all_orders[base_ord + 9..base_ord + 12] {
            if ord.len() != 3 || ord[1] != 0xFF {
                return false;
            }
            let pid = ord[0] as usize;
            if pid >= patterns.len() || !is_pattern_empty(&patterns[pid]) {
                return false;
            }
        }
    }
    true
}

fn decode_order_list_with_loop(
    raw_order: &[u8],
    patterns: &[Vec<NativeTrackerPreviewRow>],
) -> (Vec<DecodedOrderEntry>, usize) {
    let mut result = Vec::new();
    let mut entry_byte_ranges: Vec<(usize, usize)> = Vec::new();
    let mut cur_row = 0usize;
    let mut cur_transp = 0i32;
    let mut next_repeat = 1usize;
    let mut entry_start_byte: Option<usize> = None;
    let mut loop_byte_offset = 0usize;
    let mut has_loop_byte = false;

    for (i, &b) in raw_order.iter().enumerate() {
        if b == 0xFF {
            if i + 1 < raw_order.len() {
                loop_byte_offset = raw_order[i + 1] as usize;
                has_loop_byte = true;
            }
            break;
        }
        if (0xD0..=0xDF).contains(&b) {
            if entry_start_byte.is_none() {
                entry_start_byte = Some(i);
            }
            next_repeat = (b - 0xD0) as usize + 1;
            continue;
        }
        if (0xE0..=0xFE).contains(&b) {
            if entry_start_byte.is_none() {
                entry_start_byte = Some(i);
            }
            cur_transp = (b as i32) - 0xF0;
            continue;
        }

        let start_byte = entry_start_byte.unwrap_or(i);
        entry_start_byte = None;
        let pid = b as usize;
        let plen = if pid < patterns.len() {
            patterns[pid].len().max(1)
        } else {
            16
        };
        let entry = DecodedOrderEntry {
            pattern_id: pid,
            start_row: cur_row,
            pat_len: plen,
            repeat_count: next_repeat,
            transpose: cur_transp,
        };
        cur_row += entry.total_rows();
        result.push(entry);
        entry_byte_ranges.push((start_byte, i));
        next_repeat = 1;
    }

    let mut loop_idx = 0usize;
    if has_loop_byte && !entry_byte_ranges.is_empty() {
        if let Some(pos) = entry_byte_ranges
            .iter()
            .position(|&(s, e)| loop_byte_offset >= s && loop_byte_offset <= e)
        {
            loop_idx = pos;
        } else if loop_byte_offset > entry_byte_ranges[entry_byte_ranges.len() - 1].1 {
            loop_idx = entry_byte_ranges.len() - 1;
        }
    }
    (result, loop_idx)
}

fn try_parse_body(
    data: &[u8],
    num_subtunes: usize,
    channels_per_subtune: usize,
) -> Option<ParsedBody> {
    let mut pos = 101usize;
    let total_order_lists = num_subtunes.checked_mul(channels_per_subtune)?;
    let mut all_orders = Vec::with_capacity(total_order_lists);
    for _ in 0..total_order_lists {
        let len = (*data.get(pos)? as usize) + 1;
        pos += 1;
        if !(2..=256).contains(&len) || pos.checked_add(len)? > data.len() {
            return None;
        }
        let ord = &data[pos..pos + len];
        if ord[len - 2] != 0xFF {
            return None;
        }
        all_orders.push(ord.to_vec());
        pos += len;
    }

    let num_insts = *data.get(pos)? as usize;
    pos += 1;
    if num_insts > GT2_MAX_INSTRUMENTS {
        return None;
    }
    let mut instruments = Vec::with_capacity(num_insts);
    let mut instrument_names = Vec::with_capacity(num_insts);
    for _ in 0..num_insts {
        if pos.checked_add(25)? > data.len() {
            return None;
        }
        let ad = data[pos];
        let sr = data[pos + 1];
        let wt_ptr = data[pos + 2] as u16;
        let pt_ptr = data[pos + 3] as u16;
        let ft_ptr = data[pos + 4] as u16;
        let st_ptr = data[pos + 5] as u16;
        let vib_delay = data[pos + 6];
        let gate_timer = data[pos + 7];
        let first_wave = data[pos + 8];
        instrument_names.push(read_fixed_ascii(data, pos + 9, 16));
        pos += 25; // 9 header bytes + 16-byte ASCII name
        instruments.push(NativeTrackerPreviewInst {
            ad,
            sr,
            gate_timer,
            first_wave,
            vib_delay,
            is_per_note_filter: u8::from(ft_ptr > 0),
            _pad: 0,
            wt_ptr,
            pt_ptr,
            ft_ptr,
            st_ptr,
        });
    }

    let mut read_table = || -> Option<(Vec<u8>, Vec<u8>)> {
        let len = *data.get(pos)? as usize;
        pos += 1;
        let pair_bytes = len.checked_mul(2)?;
        if pos.checked_add(pair_bytes)? > data.len() {
            return None;
        }
        let l = data[pos..pos + len].to_vec();
        pos += len;
        let r = data[pos..pos + len].to_vec();
        pos += len;
        Some((l, r))
    };

    let (wt_l, wt_r) = read_table()?;
    let (pt_l, pt_r) = read_table()?;
    let (ft_l, ft_r) = read_table()?;
    let (st_l, st_r) = read_table()?;

    let num_pats = *data.get(pos)? as usize;
    pos += 1;
    if num_pats == 0 || num_pats > GT2_MAX_PATTERNS {
        return None;
    }
    let mut patterns = Vec::with_capacity(num_pats);
    for _ in 0..num_pats {
        let len_plus_1 = *data.get(pos)? as usize;
        pos += 1;
        if !(2..=129).contains(&len_plus_1) {
            return None;
        }
        let rows = len_plus_1 - 1;
        let pat_bytes = len_plus_1.checked_mul(4)?;
        if pos.checked_add(pat_bytes)? > data.len() {
            return None;
        }
        let mut pat = Vec::with_capacity(rows);
        for _ in 0..rows {
            pat.push(NativeTrackerPreviewRow {
                note: data[pos],
                inst: data[pos + 1],
                cmd: data[pos + 2],
                data: data[pos + 3],
            });
            pos += 4;
        }
        let end_marker = data[pos];
        pos += 4; // 0xFF, 0x00, 0x00, 0x00
        if end_marker != 0xFF {
            return None;
        }
        patterns.push(pat);
    }

    let mut detected_multispeed = 1i32;
    let mut has_gtultra_footer = false;
    let mut is_ntsc = false;
    let mut footer_channels: Option<u32> = None;

    if pos < data.len() && data[pos] == 0x1F && pos + 14 <= data.len() {
        has_gtultra_footer = true;
        is_ntsc = data[pos + 4] != 0;
        let ms = u32::from_le_bytes([data[pos + 10], data[pos + 11], data[pos + 12], data[pos + 13]]);
        if ms <= 16 {
            detected_multispeed = ms as i32;
        }
        if pos + 18 <= data.len() {
            let ch_count =
                u32::from_le_bytes([data[pos + 14], data[pos + 15], data[pos + 16], data[pos + 17]]);
            if matches!(ch_count, 3 | 6 | 9) {
                footer_channels = Some(ch_count);
            }
        }
    } else if pos < data.len() && data[pos] != 0x1F && (data.len() - pos) > 64 {
        return None;
    }

    Some(ParsedBody {
        channels_per_subtune,
        detected_multispeed,
        has_gtultra_footer,
        is_ntsc,
        footer_channels,
        all_orders,
        instruments,
        instrument_names,
        wt_l,
        wt_r,
        pt_l,
        pt_r,
        ft_l,
        ft_r,
        st_l,
        st_r,
        patterns,
    })
}

pub fn compute_row_timestamps(
    rows: &[NativeTrackerPreviewRow],
    num_ch: usize,
    total_rows: usize,
    st_l: &[u8],
    st_r: &[u8],
    tick_hz: f64,
    initial_tempo_ticks: i32,
) -> Vec<f64> {
    let mut times = vec![0.0f64; total_rows.max(1) + 1];
    if total_rows == 0 || num_ch == 0 || tick_hz <= 0.0 || rows.len() < num_ch * total_rows {
        return times;
    }

    let mut cur_ticks = initial_tempo_ticks.clamp(2, 127);
    let mut funk_l = 0i32;
    let mut funk_r = 0i32;
    let mut funk_active = false;
    let mut funk_step = 0usize;
    let mut t = 0.0f64;

    for r in 0..total_rows {
        times[r] = t;
        for ch in 0..num_ch {
            let cell = rows[ch * total_rows + r];
            if cell.cmd == GT2_CMD_FUNK_TEMPO && cell.data > 0 {
                let idx = cell.data as usize - 1;
                if idx < st_l.len() && idx < st_r.len() && st_l[idx] >= 2 && st_r[idx] >= 2 {
                    funk_l = st_l[idx] as i32;
                    funk_r = st_r[idx] as i32;
                    funk_active = true;
                    funk_step = 0;
                }
            } else if cell.cmd == GT2_CMD_SET_TEMPO {
                let d = cell.data;
                if d < 0x80 {
                    if d >= 2 {
                        cur_ticks = d as i32;
                        funk_active = false;
                    } else if !st_l.is_empty() && !st_r.is_empty() && st_l[0] >= 2 && st_r[0] >= 2 {
                        funk_l = st_l[0] as i32;
                        funk_r = st_r[0] as i32;
                        funk_active = true;
                        funk_step = 0;
                    }
                } else {
                    let local_t = (d & 0x7F) as i32;
                    if local_t >= 2 && ch == 0 {
                        cur_ticks = local_t;
                        funk_active = false;
                    }
                }
            }
        }

        let row_ticks = if funk_active {
            let rt = if (funk_step & 1) == 0 { funk_l } else { funk_r };
            funk_step += 1;
            rt
        } else {
            cur_ticks
        };
        t += row_ticks.max(2) as f64 / tick_hz;
    }
    times[total_rows] = t;
    times
}

/// Parses a GoatTracker 2 (`GTS3`/`GTS4`/`GTS5`) or GTUltra (2-SID / paired 3-SID) `.sng` file.
pub fn parse_sng(
    data: &[u8],
    subtune_index: usize,
    multispeed_override: Option<i32>,
    ntsc_override: Option<bool>,
) -> Result<ParsedSngSong, SngParseError> {
    if data.len() < 110 {
        return Err(SngParseError::TooSmall);
    }
    let magic = &data[0..4];
    if magic != b"GTS5" && magic != b"GTS4" && magic != b"GTS3" {
        return Err(SngParseError::UnsupportedMagic);
    }

    let title_raw = read_fixed_ascii(data, 4, 32);
    let author = read_fixed_ascii(data, 36, 32);
    let copyright = read_fixed_ascii(data, 68, 32);
    let num_subtunes = data[100];
    if num_subtunes < 1 || (num_subtunes as usize) > GT2_MAX_SUBTUNES {
        return Err(SngParseError::InvalidSubtuneCount(num_subtunes));
    }
    let sub_count_raw = num_subtunes as usize;

    let body = try_parse_body(data, sub_count_raw, 6)
        .or_else(|| try_parse_body(data, sub_count_raw, 3))
        .ok_or(SngParseError::InvalidBody)?;

    let (num_sids, logical_subtunes, active_sub, active_orders): (
        usize,
        usize,
        usize,
        Vec<&[u8]>,
    ) = if body.channels_per_subtune == 6
        && sub_count_raw >= 2
        && sub_count_raw.is_multiple_of(2)
        && body.footer_channels != Some(6)
        && is_paired_triple_sid(&body.all_orders, &body.patterns)
    {
        let ls = sub_count_raw / 2;
        let sub = subtune_index.min(ls - 1);
        let base_ord = sub * 12;
        let ords = (0..9).map(|ch| body.all_orders[base_ord + ch].as_slice()).collect();
        (3, ls, sub, ords)
    } else if body.channels_per_subtune == 6 {
        let sub = subtune_index.min(sub_count_raw - 1);
        let base_ord = sub * 6;
        let ords = (0..6).map(|ch| body.all_orders[base_ord + ch].as_slice()).collect();
        (2, sub_count_raw, sub, ords)
    } else {
        let sub = subtune_index.min(sub_count_raw - 1);
        let base_ord = sub * 3;
        let ords = (0..3).map(|ch| body.all_orders[base_ord + ch].as_slice()).collect();
        (1, sub_count_raw, sub, ords)
    };

    let num_ch = num_sids * 3;
    let mut decoded_orders = Vec::with_capacity(num_ch);
    let mut loop_indices = Vec::with_capacity(num_ch);
    for ord in &active_orders {
        let (entries, loop_idx) = decode_order_list_with_loop(ord, &body.patterns);
        decoded_orders.push(entries);
        loop_indices.push(loop_idx);
    }

    let max_end_row = decoded_orders
        .iter()
        .filter_map(|d| d.last().map(DecodedOrderEntry::end_row))
        .max()
        .unwrap_or(16);
    let total_rows = max_end_row.clamp(16, 16_384);

    let loop_row = decoded_orders
        .iter()
        .zip(loop_indices.iter())
        .filter_map(|(entries, &li)| entries.get(li).map(|e| e.start_row))
        .min()
        .unwrap_or(0)
        .min(total_rows.saturating_sub(1));

    let rest_cell = NativeTrackerPreviewRow {
        note: GT2_NOTE_REST,
        inst: 0,
        cmd: 0,
        data: 0,
    };
    let mut rows = vec![rest_cell; num_ch * total_rows];
    let mut row_patterns = vec![0xFFu8; num_ch * total_rows];
    for (ch, entries) in decoded_orders.iter().enumerate() {
        let ch_off = ch * total_rows;
        for entry in entries {
            let Some(pat) = body.patterns.get(entry.pattern_id) else {
                continue;
            };
            let pat_id = entry.pattern_id.min(0xFE) as u8;
            for rep in 0..entry.repeat_count.max(1) {
                let base_r = entry.start_row + rep * pat.len();
                for (pr, &raw_cell) in pat.iter().enumerate() {
                    let dst_r = base_r + pr;
                    if dst_r >= total_rows {
                        break;
                    }
                    let mut cell = raw_cell;
                    if entry.transpose != 0 && (GT2_NOTE_MIN..=GT2_NOTE_MAX).contains(&cell.note) {
                        cell.note = (cell.note as i32 + entry.transpose)
                            .clamp(GT2_NOTE_MIN as i32, GT2_NOTE_MAX as i32)
                            as u8;
                    }
                    rows[ch_off + dst_r] = cell;
                    row_patterns[ch_off + dst_r] = pat_id;
                }
            }
        }
    }

    let mut tempo_ticks = 6i32;
    'tempo: for r in 0..total_rows.min(16) {
        for ch in 0..num_ch {
            let cell = rows[ch * total_rows + r];
            if cell.cmd == GT2_CMD_SET_TEMPO {
                let t = if cell.data >= 0x80 {
                    (cell.data & 0x7F) as i32
                } else {
                    cell.data as i32
                };
                if t >= 2 {
                    tempo_ticks = t;
                    break 'tempo;
                }
            } else if cell.cmd == GT2_CMD_FUNK_TEMPO && cell.data > 0 {
                let idx = cell.data as usize - 1;
                if idx < body.st_l.len() && idx < body.st_r.len() {
                    let avg = (body.st_l[idx] as i32 + body.st_r[idx] as i32) / 2;
                    if avg >= 2 {
                        tempo_ticks = avg;
                        break 'tempo;
                    }
                }
            }
        }
    }

    let detected_ms = if body.has_gtultra_footer {
        body.detected_multispeed
    } else if tempo_ticks >= 18 {
        4
    } else if tempo_ticks >= 9 {
        2
    } else {
        1
    };
    let effective_ms = multispeed_override.unwrap_or(detected_ms).clamp(0, 16);
    let is_ntsc = ntsc_override.unwrap_or(body.is_ntsc);
    let frame_hz = if is_ntsc { NTSC_FPS } else { PAL_FPS };
    let tick_hz = frame_hz * if effective_ms == 0 { 0.5 } else { effective_ms.max(1) as f64 };
    let sec_per_row = (tempo_ticks as f64 / tick_hz).clamp(0.02, 0.60);
    let estimated_bpm = (60.0 / (sec_per_row * 4.0)).clamp(40.0, 240.0);

    let first_pat_rows = decoded_orders
        .iter()
        .flatten()
        .find_map(|e| body.patterns.get(e.pattern_id).map(|p| p.len()))
        .or_else(|| body.patterns.first().map(|p| p.len()))
        .unwrap_or(16);
    let bar_rows = if first_pat_rows == 12 || first_pat_rows == 24 {
        12
    } else {
        16
    };

    let row_times = compute_row_timestamps(
        &rows,
        num_ch,
        total_rows,
        &body.st_l,
        &body.st_r,
        tick_hz,
        tempo_ticks,
    );
    let duration_sec = row_times[total_rows];

    Ok(ParsedSngSong {
        title: if title_raw.is_empty() {
            "Imported SNG".to_string()
        } else {
            title_raw
        },
        author,
        copyright,
        num_sids,
        subtune_count: logical_subtunes,
        subtune_index: active_sub,
        detected_multispeed: detected_ms,
        is_ntsc,
        initial_tempo_ticks: tempo_ticks,
        instruments: body.instruments,
        instrument_names: body.instrument_names,
        wt_l: body.wt_l,
        wt_r: body.wt_r,
        pt_l: body.pt_l,
        pt_r: body.pt_r,
        ft_l: body.ft_l,
        ft_r: body.ft_r,
        st_l: body.st_l,
        st_r: body.st_r,
        rows,
        row_patterns,
        total_rows,
        row_times,
        loop_row,
        duration_sec,
        bar_rows,
        estimated_bpm,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    struct MinimalSngSpec<'a> {
        magic: &'a [u8; 4],
        title: &'a str,
        num_subtunes: u8,
        orders: &'a [&'a [u8]],
        st_l: &'a [u8],
        st_r: &'a [u8],
        patterns: &'a [&'a [[u8; 4]]],
        footer: Option<(bool, u32, Option<u32>)>,
    }

    fn build_minimal_sng(spec: MinimalSngSpec<'_>) -> Vec<u8> {
        let MinimalSngSpec {
            magic,
            title,
            num_subtunes,
            orders,
            st_l,
            st_r,
            patterns,
            footer,
        } = spec;
        let mut buf = Vec::new();
        let put_fixed = |out: &mut Vec<u8>, s: &str, n: usize| {
            let b = s.as_bytes();
            for i in 0..n {
                out.push(*b.get(i).unwrap_or(&0));
            }
        };
        buf.extend_from_slice(magic);
        put_fixed(&mut buf, title, 32);
        put_fixed(&mut buf, "ChipForge", 32);
        put_fixed(&mut buf, "2026", 32);
        buf.push(num_subtunes);

        for ord in orders {
            buf.push((ord.len() - 1) as u8);
            buf.extend_from_slice(ord);
        }

        // 1 simple instrument
        buf.push(1);
        buf.extend_from_slice(&[0x09, 0xA6, 0, 0, 0, 0, 0, 0x02, 0x21]);
        put_fixed(&mut buf, "Lead", 16);

        // wt, pt, ft empty; st custom
        buf.extend_from_slice(&[0; 3]);
        buf.push(st_l.len() as u8);
        buf.extend_from_slice(st_l);
        buf.extend_from_slice(st_r);

        buf.push(patterns.len() as u8);
        for pat in patterns {
            buf.push((pat.len() + 1) as u8);
            for row in *pat {
                buf.extend_from_slice(row);
            }
            buf.extend_from_slice(&[0xFF, 0x00, 0x00, 0x00]);
        }

        if let Some((ntsc, ms, ch_opt)) = footer {
            buf.push(0x1F);
            buf.extend_from_slice(&[0, 0, 0]);
            buf.push(u8::from(ntsc));
            buf.extend_from_slice(&[0; 5]);
            buf.extend_from_slice(&ms.to_le_bytes());
            if let Some(ch) = ch_opt {
                buf.extend_from_slice(&ch.to_le_bytes());
            }
        }
        buf
    }

    #[test]
    fn parses_real_chiptune_march_example() {
        let data = include_bytes!("../../../src/ChipForge.Gui/Examples/chiptune_march.sng");
        let parsed = parse_sng(data, 0, None, None).expect("chiptune_march.sng should parse");
        assert_eq!(parsed.num_sids, 1);
        assert!(parsed.subtune_count >= 1);
        assert!(parsed.total_rows >= 16);
        assert!(parsed.duration_sec > 1.0);
        assert!(!parsed.instruments.is_empty());
        assert_eq!(parsed.rows.len(), 3 * parsed.total_rows);
    }

    #[test]
    fn parses_gts3_with_repeat_transpose_loop_and_funktempo() {
        let pat0: [[u8; 4]; 4] = [
            [0x60 + 24, 1, GT2_CMD_FUNK_TEMPO, 1],
            [GT2_NOTE_REST, 0, 0, 0],
            [0x60 + 28, 1, 0, 0],
            [GT2_NOTE_REST, 0, 0, 0],
        ];
        // Order: repeat 2x, transpose +12, pat0, loop back to byte 0
        let ord0: [u8; 5] = [0xD1, 0xFC, 0x00, 0xFF, 0x00];
        let ord_rest: [u8; 3] = [0x00, 0xFF, 0x00];
        let data = build_minimal_sng(MinimalSngSpec {
            magic: b"GTS3",
            title: "Funk Test",
            num_subtunes: 1,
            orders: &[&ord0, &ord_rest, &ord_rest],
            st_l: &[6],
            st_r: &[4],
            patterns: &[&pat0],
            footer: None,
        });
        let song = parse_sng(&data, 0, None, None).expect("GTS3 parse");
        assert_eq!(song.title, "Funk Test");
        assert_eq!(song.num_sids, 1);
        assert_eq!(song.rows[0].note, 0x60 + 36); // transposed +12
        assert_eq!(song.rows[4].note, 0x60 + 36); // repeated 2nd time
        // Funktempo alternating 6, 4, 6, 4 ticks @ PAL 50.12 Hz -> row0=0, row1=6/fps, row2=10/fps
        let dt0 = song.row_times[1] - song.row_times[0];
        let dt1 = song.row_times[2] - song.row_times[1];
        assert!((dt0 - 6.0 / PAL_FPS).abs() < 1e-6);
        assert!((dt1 - 4.0 / PAL_FPS).abs() < 1e-6);
    }

    #[test]
    fn parses_gtultra_2sid_and_paired_3sid_with_ntsc_footer() {
        let pat_note: [[u8; 4]; 16] = [[GT2_NOTE_REST, 0, 0, 0]; 16];
        let pat_empty: [[u8; 4]; 16] = [[GT2_NOTE_REST, 0, 0, 0]; 16];
        let ord: [u8; 3] = [0x00, 0xFF, 0x00];
        let ord_dummy: [u8; 3] = [0x01, 0xFF, 0x00];

        // 2-SID (footer says 6 ch, NTSC, 2x)
        let data2 = build_minimal_sng(MinimalSngSpec {
            magic: b"GTS5",
            title: "Dual",
            num_subtunes: 1,
            orders: &[&ord, &ord, &ord, &ord, &ord, &ord],
            st_l: &[],
            st_r: &[],
            patterns: &[&pat_note],
            footer: Some((true, 2, Some(6))),
        });
        let s2 = parse_sng(&data2, 0, None, None).expect("2-SID parse");
        assert_eq!(s2.num_sids, 2);
        assert!(s2.is_ntsc);
        assert_eq!(s2.detected_multispeed, 2);

        // Paired 3-SID (2 physical 6-ch subtunes = 1 logical 9-ch subtune, orderlists 9..11 dummy empty)
        let data3 = build_minimal_sng(MinimalSngSpec {
            magic: b"GTS5",
            title: "Triple",
            num_subtunes: 2,
            orders: &[
                &ord, &ord, &ord, &ord, &ord, &ord,
                &ord, &ord, &ord, &ord_dummy, &ord_dummy, &ord_dummy,
            ],
            st_l: &[],
            st_r: &[],
            patterns: &[&pat_note, &pat_empty],
            footer: Some((false, 1, None)),
        });
        let s3 = parse_sng(&data3, 0, None, None).expect("3-SID parse");
        assert_eq!(s3.num_sids, 3);
        assert_eq!(s3.subtune_count, 1);
    }

    #[test]
    fn rejects_corrupt_or_truncated_inputs_without_panicking() {
        assert_eq!(parse_sng(&[], 0, None, None).unwrap_err(), SngParseError::TooSmall);
        let mut bad_magic = vec![0u8; 120];
        bad_magic[0..4].copy_from_slice(b"NOPE");
        assert_eq!(
            parse_sng(&bad_magic, 0, None, None).unwrap_err(),
            SngParseError::UnsupportedMagic
        );
        let mut bad_sub = vec![0u8; 120];
        bad_sub[0..4].copy_from_slice(b"GTS5");
        bad_sub[100] = 0;
        assert_eq!(
            parse_sng(&bad_sub, 0, None, None).unwrap_err(),
            SngParseError::InvalidSubtuneCount(0)
        );
        let mut bad_body = vec![0u8; 120];
        bad_body[0..4].copy_from_slice(b"GTS5");
        bad_body[100] = 1;
        bad_body[101] = 200; // truncated orderlist
        assert_eq!(
            parse_sng(&bad_body, 0, None, None).unwrap_err(),
            SngParseError::InvalidBody
        );
    }
}
