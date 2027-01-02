use super::{
    alloc_progressive_buffer, begin_progressive_player_session, launch_progressive_render,
    ProgressiveAudioBuffer, ProgressiveOutputState, CTRL_STRIDE, MAX_SCOPE_VOICES,
};
use chipforge_sid_core::sid_length::{analyze_sid_structure, SidEndKind};
use chipforge_sid_core::sid_parser::{parse_sid, SidClock, SidFormat, SidModel};
use chipforge_sid_core::sid_player::SidPlayer;
use std::sync::atomic::{AtomicBool, Ordering};

/// C ABI metadata & structure summary for a `.sid` (PSID/RSID) file.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeSidFileInfo {
    /// `0` = PSID, `1` = RSID.
    pub format: u8,
    pub version: u8,
    pub num_sids: u8,
    /// `0` = Unknown, `1` = PAL, `2` = NTSC, `3` = Both.
    pub clock: u8,
    /// Per-chip model from header: `0` = Unknown, `1` = MOS6581, `2` = MOS8580, `3` = Both.
    pub sid_models: [u8; 3],
    /// `0` = Silence, `1` = Loop, `2` = Fallback.
    pub end_kind: u8,
    pub songs: u16,
    pub start_song: u16,
    pub active_subtune: u16,
    pub _pad0: u16,
    pub sid_addresses: [u16; 3],
    pub _pad1: u16,
    pub load_addr: u16,
    pub init_addr: u16,
    pub play_addr: u16,
    pub _pad2: u16,
    pub speed_flags: u32,
    pub _pad_dur: u32,
    pub duration_sec: f64,
    pub loop_start_sec: f64,
    pub loop_end_sec: f64,
    /// RFC 1321 MD5 lowercase hex (32 ASCII bytes + NUL terminator) for HVSC Songlengths compatibility.
    pub md5: [u8; 33],
    pub _pad3: [u8; 7],
}

fn encode_clock(c: SidClock) -> u8 {
    match c {
        SidClock::Unknown => 0,
        SidClock::Pal => 1,
        SidClock::Ntsc => 2,
        SidClock::Both => 3,
    }
}

fn encode_model(m: SidModel) -> u8 {
    match m {
        SidModel::Unknown => 0,
        SidModel::Mos6581 => 1,
        SidModel::Mos8580 => 2,
        SidModel::Both => 3,
    }
}

fn encode_end_kind(k: SidEndKind) -> u8 {
    match k {
        SidEndKind::Silence => 0,
        SidEndKind::Loop => 1,
        SidEndKind::Fallback => 2,
    }
}

/// Parses a `.sid` file header and performs a fast CPU-only structure/duration scan for `subtune`.
pub fn inspect_sid_file(
    bytes: &[u8],
    subtune: Option<usize>,
    ntsc_override: Option<bool>,
    max_scan_sec: f64,
) -> Option<(NativeSidFileInfo, String, String, String)> {
    let header = parse_sid(bytes).ok()?;
    let active = subtune
        .unwrap_or_else(|| header.start_song.saturating_sub(1) as usize)
        .min(header.songs.saturating_sub(1) as usize);
    let scan_sec = if max_scan_sec.is_finite() && max_scan_sec > 0.0 {
        max_scan_sec.clamp(5.0, 600.0)
    } else {
        240.0
    };
    let report = analyze_sid_structure(bytes, Some(active), ntsc_override, scan_sec).ok()?;

    let mut md5 = [0u8; 33];
    let md5_bytes = header.md5.as_bytes();
    let copy_len = md5_bytes.len().min(32);
    md5[..copy_len].copy_from_slice(&md5_bytes[..copy_len]);

    let info = NativeSidFileInfo {
        format: match header.format {
            SidFormat::Psid => 0,
            SidFormat::Rsid => 1,
        },
        version: header.version as u8,
        num_sids: header.num_sids.clamp(1, 3) as u8,
        clock: encode_clock(header.clock),
        sid_models: [
            encode_model(header.sid_models[0]),
            encode_model(header.sid_models[1]),
            encode_model(header.sid_models[2]),
        ],
        end_kind: encode_end_kind(report.kind),
        songs: header.songs,
        start_song: header.start_song,
        active_subtune: active as u16,
        _pad0: 0,
        sid_addresses: header.sid_addresses,
        _pad1: 0,
        load_addr: header.load_addr,
        init_addr: header.init_addr,
        play_addr: header.play_addr,
        _pad2: 0,
        speed_flags: header.speed_flags,
        _pad_dur: 0,
        duration_sec: report.duration_sec.max(1.0),
        loop_start_sec: report.loop_start_sec.max(0.0),
        loop_end_sec: report.loop_end_sec.max(0.0),
        md5,
        _pad3: [0u8; 7],
    };

    Some((info, header.title, header.author, header.released))
}

struct SidChunkRenderState {
    player: SidPlayer,
    num_chips: usize,
    chip_scale: f32,
    out: ProgressiveOutputState,
    cur_sample: usize,
    total_frames: usize,
    ended: bool,
}

impl SidChunkRenderState {
    fn render_chunk(
        &mut self,
        buf: &ProgressiveAudioBuffer,
        chunk_start: usize,
        chunk_end: usize,
        cancel: &AtomicBool,
    ) -> bool {
        let len = chunk_end.saturating_sub(chunk_start);
        if len == 0 {
            return true;
        }

        let mut chunk_pcm = vec![0.0_f32; len * 2];
        let mut chunk_voice = self.out.alloc_voice_chunk(len);
        let mut chunk_voice_mix = self.out.alloc_voice_chunk(len);
        let mut pre = [[0.0_f32; 3]; 3];
        let mut post = [[0.0_f32; 3]; 3];
        let mut regs = [[0_u8; 25]; 3];

        for local in 0..len {
            if (local & 1023) == 0 && cancel.load(Ordering::Relaxed) {
                return false;
            }
            let global_f = chunk_start + local;
            if self.ended || global_f >= self.total_frames {
                break;
            }
            let Some((l, r)) = self
                .player
                .render_sample_with_telemetry(&mut pre, &mut post, &mut regs)
            else {
                self.ended = true;
                break;
            };
            chunk_pcm[local * 2] = l;
            chunk_pcm[local * 2 + 1] = r;

            let write_ctrl = local == 0 || (global_f & (CTRL_STRIDE - 1)) == 0;
            let ctrl_blk = global_f / CTRL_STRIDE;
            for c_idx in 0..self.num_chips {
                let mv_scale = (regs[c_idx][24] & 0x0F) as f32 / 15.0;
                if write_ctrl {
                    if let Some(reg_slot) = buf.chip_regs.get(c_idx).and_then(|c| c.get(ctrl_blk)) {
                        for (dst, &val) in reg_slot.iter().zip(regs[c_idx].iter()) {
                            dst.store(val, Ordering::Relaxed);
                        }
                    }
                }
                let v_base = c_idx * 3;
                for v in 0..3 {
                    let g_v = v_base + v;
                    if g_v < MAX_SCOPE_VOICES && self.out.used_voices[g_v] {
                        chunk_voice[g_v][local] = pre[c_idx][v] * mv_scale;
                        chunk_voice_mix[g_v][local] = post[c_idx][v] * self.chip_scale;
                        if write_ctrl {
                            if let Some(ctrl_row) =
                                buf.voice_ctrl.get(g_v).and_then(|c| c.get(ctrl_blk))
                            {
                                ctrl_row.store(regs[c_idx][v * 7 + 4], Ordering::Relaxed);
                            }
                        }
                    }
                }
            }
            self.cur_sample = self.cur_sample.saturating_add(1);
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

/// Loads a `.sid` (PSID/RSID) file into the desktop progressive audio buffer using `chipforge_sid_core::sid_player`.
/// Returns total rendered frame count, or `0` on parse/allocation failure.
#[allow(clippy::too_many_arguments)]
pub fn load_sid_file_progressive(
    bytes: &[u8],
    subtune: Option<usize>,
    chip_is_6581_mask: i32,
    ntsc_override: i32,
    stereo_mode: u8,
    duration_sec: f64,
    sample_rate: u32,
) -> usize {
    let sr = sample_rate.clamp(22_050, 192_000);
    let mut player = SidPlayer::new(sr);
    player.set_track_voice_filters(true);
    let num_chips = match player.load_sid(bytes, subtune) {
        Ok(hdr) => hdr.num_sids.clamp(1, 3),
        Err(_) => return 0,
    };

    if chip_is_6581_mask >= 0 {
        for c in 0..num_chips {
            player.set_chip_is_6581(c, (chip_is_6581_mask & (1 << c)) != 0);
        }
    }
    match ntsc_override {
        0 => player.set_ntsc(false),
        1 => player.set_ntsc(true),
        _ => {}
    }
    player.set_stereo_mode(stereo_mode.min(2));

    let eff_dur = if duration_sec.is_finite() && duration_sec > 0.0 {
        duration_sec.clamp(1.0, 3600.0)
    } else {
        180.0
    };
    player.set_duration_sec(eff_dur);
    player.set_loop_sec(false, 0.0, 0.0);

    let total_frames = ((eff_dur * sr as f64).round() as usize).max(1);
    let mut used_voices = [false; MAX_SCOPE_VOICES];
    for v in 0..(num_chips * 3).min(MAX_SCOPE_VOICES) {
        used_voices[v] = true;
    }

    let Some(prog_buf) = alloc_progressive_buffer(sr, total_frames, used_voices, true) else {
        return 0;
    };
    let my_epoch = begin_progressive_player_session();
    let chip_scale = player.chip_scale();
    let mut state = SidChunkRenderState {
        player,
        num_chips,
        chip_scale,
        out: ProgressiveOutputState::new(sr, total_frames, used_voices),
        cur_sample: 0,
        total_frames,
        ended: false,
    };

    launch_progressive_render(sr, total_frames, my_epoch, prog_buf, move |buf, s, e, c| {
        state.render_chunk(buf, s, e, c)
    })
}
