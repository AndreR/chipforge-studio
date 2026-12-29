use crate::resid_fp::FilterFp;
use std::sync::LazyLock;

pub static RESID_WAVETABLES: &[u8] = include_bytes!("../assets/resid_wavetables.bin");

pub const PAL_SID_FREQ_SCALE: f64 = 985248.4 / 16777216.0;
pub const PAL_FPS: f64 = 985248.0 / 19656.0;
pub const NTSC_FPS: f64 = 1_022_727.0 / 17_095.0;

// GoatTracker 2 note & pattern FX constants
pub const GT2_NOTE_MIN: u8 = 0x60;
pub const GT2_NOTE_MAX: u8 = 0xBC;
pub const GT2_NOTE_REST: u8 = 0xBD;
pub const GT2_NOTE_KEYOFF: u8 = 0xBE;
pub const GT2_NOTE_KEYON: u8 = 0xBF;

pub const GT2_CMD_NONE: u8 = 0x00;
pub const GT2_CMD_PORTA_UP: u8 = 0x01;
pub const GT2_CMD_PORTA_DOWN: u8 = 0x02;
pub const GT2_CMD_TONE_PORTA: u8 = 0x03;
pub const GT2_CMD_VIBRATO: u8 = 0x04;
pub const GT2_CMD_SET_AD: u8 = 0x05;
pub const GT2_CMD_SET_SR: u8 = 0x06;
pub const GT2_CMD_SET_WAVE: u8 = 0x07;
pub const GT2_CMD_SET_WAVE_PTR: u8 = 0x08;
pub const GT2_CMD_SET_PULSE_PTR: u8 = 0x09;
pub const GT2_CMD_SET_FILTER_PTR: u8 = 0x0A;
pub const GT2_CMD_STOP_FILTER: u8 = 0x0B;
pub const GT2_CMD_SET_FILTER_CUTOFF: u8 = 0x0C;
pub const GT2_CMD_SET_MASTER_VOL: u8 = 0x0D;
pub const GT2_CMD_FUNK_TEMPO: u8 = 0x0E;
pub const GT2_CMD_SET_TEMPO: u8 = 0x0F;
pub const GT2_CMD_NOTE_DELAY: u8 = 0x10;
pub const GT2_CMD_NOTE_CUT: u8 = 0x11;

pub const GT2_MAX_SUBTUNES: usize = 32;
pub const GT2_MAX_INSTRUMENTS: usize = 63;
pub const GT2_MAX_PATTERNS: usize = 208;

#[rustfmt::skip]
pub const GT2_FREQTBLLO: [u8; 128] = [
    0x17,0x27,0x39,0x4b,0x5f,0x74,0x8a,0xa1,0xba,0xd4,0xf0,0x0e,
    0x2d,0x4e,0x71,0x96,0xbe,0xe8,0x14,0x43,0x74,0xa9,0xe1,0x1c,
    0x5a,0x9c,0xe2,0x2d,0x7c,0xcf,0x28,0x85,0xe8,0x52,0xc1,0x37,
    0xb4,0x39,0xc5,0x5a,0xf7,0x9e,0x4f,0x0a,0xd1,0xa3,0x82,0x6e,
    0x68,0x71,0x8a,0xb3,0xee,0x3c,0x9e,0x15,0xa2,0x46,0x04,0xdc,
    0xd0,0xe2,0x14,0x67,0xdd,0x79,0x3c,0x29,0x44,0x8d,0x08,0xb8,
    0xa1,0xc5,0x28,0xcd,0xba,0xf1,0x78,0x53,0x87,0x1a,0x10,0x71,
    0x42,0x89,0x4f,0x9b,0x74,0xe2,0xf0,0xa6,0x0e,0x33,0x20,0xff,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
];

#[rustfmt::skip]
pub const GT2_FREQTBLHI: [u8; 128] = [
    0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x01,0x02,
    0x02,0x02,0x02,0x02,0x02,0x02,0x03,0x03,0x03,0x03,0x03,0x04,
    0x04,0x04,0x04,0x05,0x05,0x05,0x06,0x06,0x06,0x07,0x07,0x08,
    0x08,0x09,0x09,0x0a,0x0a,0x0b,0x0c,0x0d,0x0d,0x0e,0x0f,0x10,
    0x11,0x12,0x13,0x14,0x15,0x17,0x18,0x1a,0x1b,0x1d,0x1f,0x20,
    0x22,0x24,0x27,0x29,0x2b,0x2e,0x31,0x34,0x37,0x3a,0x3e,0x41,
    0x45,0x49,0x4e,0x52,0x57,0x5c,0x62,0x68,0x6e,0x75,0x7c,0x83,
    0x8b,0x93,0x9c,0xa5,0xaf,0xb9,0xc4,0xd0,0xdd,0xea,0xf8,0xff,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
    0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,
];

pub const RESID_6581_FC: [f32; 27] = [
    0.0, 128.0, 256.0, 384.0, 512.0, 640.0, 768.0, 832.0, 896.0, 960.0, 992.0, 1008.0, 1016.0,
    1023.0, 1024.0, 1032.0, 1056.0, 1088.0, 1120.0, 1152.0, 1280.0, 1408.0, 1536.0, 1664.0, 1792.0,
    1920.0, 2047.0,
];

pub const RESID_6581_HZ: [f32; 27] = [
    220.0, 230.0, 250.0, 300.0, 420.0, 780.0, 1600.0, 2300.0, 3200.0, 4300.0, 5000.0, 5400.0,
    5700.0, 6000.0, 4600.0, 4800.0, 5300.0, 6000.0, 6600.0, 7200.0, 9500.0, 12000.0, 14500.0,
    16000.0, 17100.0, 17700.0, 18000.0,
];

pub const RESID_8580_FC: [f32; 25] = [
    0.0, 32.0, 64.0, 96.0, 128.0, 160.0, 192.0, 256.0, 320.0, 384.0, 512.0, 640.0, 768.0, 896.0,
    1024.0, 1152.0, 1280.0, 1408.0, 1536.0, 1664.0, 1792.0, 1920.0, 1984.0, 2040.0, 2047.0,
];

pub const RESID_8580_HZ: [f32; 25] = [
    30.0, 330.0, 672.0, 920.0, 1218.0, 1486.0, 1753.0, 2246.0, 2694.0, 3178.0, 4141.0, 5220.0,
    6261.0, 7266.0, 8157.0, 9158.0, 9948.0, 10805.0, 11544.0, 12131.0, 12748.0, 13396.0, 13480.0,
    13620.0, 13650.0,
];

#[inline]
pub fn gt2_note_to_freq_word(note_idx: i32) -> u16 {
    let idx = note_idx.clamp(0, 127) as usize;
    (GT2_FREQTBLLO[idx] as u16) | ((GT2_FREQTBLHI[idx] as u16) << 8)
}

#[inline]
pub fn midi_pitch_to_hz(midi_pitch: i32) -> f64 {
    let note_idx = (midi_pitch - 12).clamp(0, 95);
    (gt2_note_to_freq_word(note_idx) as f64 * PAL_SID_FREQ_SCALE).max(20.0)
}

#[inline]
pub fn layer_vol_to_gain(vol: u8) -> f32 {
    (vol.clamp(1, 15) as f32) / 15.0
}

static CUTOFF_LUT_6581: LazyLock<[f32; 256]> = LazyLock::new(|| {
    let mut lut = [0.0f32; 256];
    for (i, slot) in lut.iter_mut().enumerate() {
        *slot = FilterFp::cutoff_hz_for_fc((i as u16) * 8, true) as f32;
    }
    lut
});

static CUTOFF_LUT_8580: LazyLock<[f32; 256]> = LazyLock::new(|| {
    let mut lut = [0.0f32; 256];
    for (i, slot) in lut.iter_mut().enumerate() {
        *slot = FilterFp::cutoff_hz_for_fc((i as u16) * 8, false) as f32;
    }
    lut
});

#[inline]
pub fn cutoff_hz_lut(is_6581: bool) -> &'static [f32; 256] {
    if is_6581 {
        &CUTOFF_LUT_6581
    } else {
        &CUTOFF_LUT_8580
    }
}

#[inline]
pub fn gt2_cutoff_byte_to_hz(cutoff_byte: f64, is_6581: bool) -> f64 {
    let c = cutoff_byte.clamp(0.0, 255.0);
    if (c - c.round()).abs() < 1e-9 {
        return cutoff_hz_lut(is_6581)[c.round() as usize] as f64;
    }
    let fc11 = (c * 8.0).round().clamp(0.0, 2047.0) as u16;
    FilterFp::cutoff_hz_for_fc(fc11, is_6581)
}
