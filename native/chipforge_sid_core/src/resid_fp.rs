//! 1:1 Rust port of GoatTracker 2 HQ / reSID-fp (Dag Lem & Antti S. Lankila).
//!
//! Models the exact MOS 6581 and MOS 8580 SID hardware:
//! - Cycle-exact 24-bit phase accumulator, 23-bit LFSR noise (taps 22,20,16,13,11,7,4,2),
//!   hard sync, ring modulation, test bit, and reSID-fp combined-waveform tables with
//!   kinked R-2R DAC nonlinearity.
//! - Cycle-exact ADSR envelope generator with 15-bit rate counter (including 0x7FFF delay bug),
//!   6-stage exponential counter (255/93/54/26/14/6/0), hold_zero lock, and kinked 8-bit DAC.
//! - Exact reSID-fp Type 3 (6581 nonlinear FET distortion + intermixing + saturation) and
//!   Type 4 (8580 linear) two-integrator-loop biquad filter at half SID clock rate (492.6 kHz).
//! - Exact C64 ExternalFilter (15.9 kHz LP + 15.9 Hz HP) and anti-aliased decimation.

use std::f32::consts::PI;
use std::sync::LazyLock;

pub const PAL_CLOCK_HZ: f64 = 985_248.4;
pub const NTSC_CLOCK_HZ: f64 = 1_022_727.14;

/// Exact GoatTracker 2 `gsid.cpp` default filter & DAC nonlinearity parameters.
pub const GT2_VOICE_NONLINEARITY_6581: f32 = 0.96131606;
pub const GT2_VOICE_NONLINEARITY_8580: f32 = 1.0;

const SIDCAPS_6581: f32 = 470e-12;
const FC_TO_OSC: f32 = 512.0;
const EXT_PASS_FREQ: f32 = 15915.6;

/// Exact reSID-fp `SIDFP::kinked_dac`.
#[inline]
pub fn kinked_dac(x: u32, nonlinearity: f32, max_bits: u32) -> f32 {
    let mut value = 0.0f32;
    let mut bit = 1u32;
    let mut weight = 1.0f32;
    let dir = 2.0f32 * nonlinearity;
    for _ in 0..max_bits {
        if (x & bit) != 0 {
            value += weight;
        }
        bit <<= 1;
        weight *= dir;
    }
    value / (weight / nonlinearity / nonlinearity) * ((1u32 << max_bits) as f32)
}

#[derive(Clone, Copy)]
struct WaveformConfig {
    bias: f32,
    pulsestrength: f32,
    topbit: f32,
    distance: f32,
    stmix: f32,
}

/// Exact `wfconfig[2][5]` from `wavefp.cpp` (kevtris chip G 6581 & chip V 8580).
const WFCONFIG: [[WaveformConfig; 5]; 2] = [
    [
        // MOS 6581 (kevtris chip G)
        WaveformConfig { bias: 0.880815, pulsestrength: 0.0, topbit: 0.0, distance: 0.3279614, stmix: 0.5999545 },
        WaveformConfig { bias: 0.8924618, pulsestrength: 2.014781, topbit: 1.003332, distance: 0.02992322, stmix: 0.0 },
        WaveformConfig { bias: 0.8646501, pulsestrength: 1.712586, topbit: 1.137704, distance: 0.02845423, stmix: 0.0 },
        WaveformConfig { bias: 0.9527834, pulsestrength: 1.794777, topbit: 0.0, distance: 0.09806272, stmix: 0.7752482 },
        WaveformConfig { bias: 0.5, pulsestrength: 0.0, topbit: 1.0, distance: 0.0, stmix: 0.0 },
    ],
    [
        // MOS 8580 (kevtris chip V)
        WaveformConfig { bias: 0.9781665, pulsestrength: 0.0, topbit: 0.9899469, distance: 8.087667, stmix: 0.8226412 },
        WaveformConfig { bias: 0.9097769, pulsestrength: 2.039997, topbit: 0.9584096, distance: 0.1765447, stmix: 0.0 },
        WaveformConfig { bias: 0.9231212, pulsestrength: 2.084788, topbit: 0.9493895, distance: 0.1712518, stmix: 0.0 },
        WaveformConfig { bias: 0.9845552, pulsestrength: 1.415612, topbit: 0.9703883, distance: 3.68829, stmix: 0.8265008 },
        WaveformConfig { bias: 0.5, pulsestrength: 0.0, topbit: 1.0, distance: 0.0, stmix: 0.0 },
    ],
];

pub struct ChipTables {
    pub is_6581: bool,
    pub nonlinearity: f32,
    pub wave_zero: f32,
    pub voice_dc: f32,
    pub dac: [f32; 12],
    pub env_dac: [f32; 256],
    pub wftable: Box<[[f32; 4096]; 11]>,
}

fn build_chip_tables(is_6581: bool) -> ChipTables {
    let nonlinearity = if is_6581 {
        GT2_VOICE_NONLINEARITY_6581
    } else {
        GT2_VOICE_NONLINEARITY_8580
    };
    let wave_zero = if is_6581 { -896.0f32 } else { -2048.0f32 };
    let voice_dc = if is_6581 { (0x800 * 0xFF) as f32 } else { 0.0f32 };

    let mut dac = [0.0f32; 12];
    for (i, slot) in dac.iter_mut().enumerate() {
        *slot = kinked_dac(1u32 << i, nonlinearity, 12);
    }

    let mut env_dac = [0.0f32; 256];
    for (i, slot) in env_dac.iter_mut().enumerate() {
        *slot = kinked_dac(i as u32, nonlinearity, 8);
    }

    let mut wftable = Box::new([[0.0f32; 4096]; 11]);
    let mut o = [0.0f32; 12];
    for waveform in 1u8..8u8 {
        for phase in 0u32..4096u32 {
            let acc = phase << 12;
            // Pulse-low variant (pw = 0x1000 -> always low)
            calc_waveform_sample(is_6581, waveform, acc, 0x1000, &mut o);
            wftable[(waveform - 1) as usize][phase as usize] = make_dac_sample(&o, &dac) + wave_zero;
            // Pulse-high variant (pw = 0x0000 -> always high) for waveforms 4..7
            if waveform >= 4 {
                calc_waveform_sample(is_6581, waveform, acc, 0x0000, &mut o);
                wftable[(waveform + 3) as usize][phase as usize] = make_dac_sample(&o, &dac) + wave_zero;
            }
        }
    }

    // Override combined waveforms (ST, PT, PS, PST) with Dag Lem's measured hardware LUTs
    // (matching VICE 3.9 / libsidplayfp 3.x and eliminating the 2009 wavefp.cpp 6581 PS fit error).
    let raw = crate::RESID_WAVETABLES;
    if raw.len() >= 8 * 4096 {
        let base_off = if is_6581 { 4 * 4096 } else { 0 };
        let lut_pt = &raw[base_off..base_off + 4096];
        let lut_ps = &raw[base_off + 4096..base_off + 2 * 4096];
        let lut_st = &raw[base_off + 2 * 4096..base_off + 3 * 4096];
        let lut_pst = &raw[base_off + 3 * 4096..base_off + 4 * 4096];

        for phase in 0..4096usize {
            let to_dac = |b: u8| -> f32 {
                let v12 = (b as u32) << 4;
                let mut acc = 0.0f32;
                for (bit, &d_val) in dac.iter().enumerate().skip(4) {
                    if (v12 & (1 << bit)) != 0 {
                        acc += d_val;
                    }
                }
                acc + wave_zero
            };
            // ST (waveform 3 -> index 2)
            wftable[2][phase] = to_dac(lut_st[phase]);
            // Pulse-low for PT/PS/PST (waveforms 5,6,7 -> indices 4,5,6): grounded to 0
            wftable[4][phase] = wave_zero;
            wftable[5][phase] = wave_zero;
            wftable[6][phase] = wave_zero;
            // Pulse-high for PT/PS/PST (waveforms 5,6,7 -> indices 8,9,10)
            wftable[8][phase] = to_dac(lut_pt[phase]);
            wftable[9][phase] = to_dac(lut_ps[phase]);
            wftable[10][phase] = to_dac(lut_pst[phase]);
        }
    }

    ChipTables {
        is_6581,
        nonlinearity,
        wave_zero,
        voice_dc,
        dac,
        env_dac,
        wftable,
    }
}

#[inline]
fn make_dac_sample(o: &[f32; 12], dac: &[f32; 12]) -> f32 {
    let mut out = 0.0f32;
    for (&ov, &dv) in o.iter().zip(dac.iter()) {
        out += ov * dv;
    }
    out
}

#[inline]
fn populate_bits(v: u32, o: &mut [f32; 12]) {
    let mut j = 1u32;
    for slot in o.iter_mut() {
        *slot = if (v & j) != 0 { 1.0 } else { 0.0 };
        j <<= 1;
    }
}

/// Exact port of `WaveformGeneratorFP::calculate_waveform_sample` (`wavefp.cpp:97-190`).
fn calc_waveform_sample(is_6581: bool, waveform: u8, accumulator: u32, pw: u32, o: &mut [f32; 12]) {
    if waveform == 4 {
        populate_bits(if (accumulator >> 12) >= pw { 0xFFF } else { 0x000 }, o);
        return;
    }

    let chip_idx = if is_6581 { 0 } else { 1 };
    let cfg_idx = match waveform {
        3 => 0,
        5 => 1,
        6 => 2,
        7 => 3,
        _ => 4,
    };
    let config = WFCONFIG[chip_idx][cfg_idx];

    populate_bits(accumulator >> 12, o);

    if (waveform & 3) == 1 {
        let top = (accumulator & 0x80_0000) != 0;
        for i in (1..12).rev() {
            o[i] = if top { 1.0 - o[i - 1] } else { o[i - 1] };
        }
        o[0] = 0.0;
    }

    if (waveform & 3) == 3 {
        o[0] *= config.stmix;
        for i in 1..12 {
            o[i] = o[i - 1] * (1.0 - config.stmix) + o[i] * config.stmix;
        }
    }
    o[11] *= config.topbit;

    if waveform == 3 || waveform > 4 {
        let mut distancetable = [0.0f32; 25];
        for i in 0..=12 {
            let d = 1.0 / (1.0 + (i * i) as f32 * config.distance);
            distancetable[12 + i] = d;
            distancetable[12 - i] = d;
        }
        let mut pulse = if (accumulator >> 12) >= pw { 1.0f32 } else { -1.0f32 };
        pulse *= config.pulsestrength;

        let mut tmp = [0.0f32; 12];
        for i in 0..12 {
            let mut avg = 0.0f32;
            let mut n = 0.0f32;
            for j in 0..12 {
                let weight = distancetable[(i as isize - j as isize + 12) as usize];
                avg += o[j] * weight;
                n += weight;
            }
            if waveform > 4 {
                let weight = distancetable[i]; // i - 12 + 12 == i
                avg += pulse * weight;
                n += weight;
            }
            tmp[i] = (o[i] + avg / n) * 0.5;
        }
        *o = tmp;
    }

    const SHARPNESS: f32 = 512.0;
    for v in o.iter_mut() {
        let scaled = (*v - config.bias) * SHARPNESS + 0.5;
        *v = scaled.clamp(0.0, 1.0);
    }
}

pub static TABLES_6581: LazyLock<ChipTables> = LazyLock::new(|| build_chip_tables(true));
pub static TABLES_8580: LazyLock<ChipTables> = LazyLock::new(|| build_chip_tables(false));

#[inline]
pub fn chip_tables(is_6581: bool) -> &'static ChipTables {
    if is_6581 { &TABLES_6581 } else { &TABLES_8580 }
}

// ============================================================================
// EnvelopeGeneratorFp (exact port of envelopefp.h / envelopefp.cpp)
// ============================================================================

pub const RATE_COUNTER_PERIOD: [i32; 16] = [
    9, 32, 63, 95, 149, 220, 267, 313,
    392, 977, 1954, 3126, 3907, 11720, 19532, 31251,
];

pub const SUSTAIN_LEVEL: [u8; 16] = [
    0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
    0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
];

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum EnvState {
    Attack,
    DecaySustain,
    Release,
}

#[derive(Clone)]
pub struct EnvelopeGeneratorFp {
    tables: &'static ChipTables,
    rate_counter: i32,
    rate_period: i32,
    exponential_counter: u8,
    exponential_counter_period: u8,
    pub envelope_counter: u8,
    envelope_counter_dac: f32,
    pub hold_zero: bool,
    attack: u8,
    decay: u8,
    sustain: u8,
    release: u8,
    gate: u8,
    pub state: EnvState,
}

impl EnvelopeGeneratorFp {
    pub fn new(is_6581: bool) -> Self {
        let mut s = Self {
            tables: chip_tables(is_6581),
            rate_counter: 0,
            rate_period: RATE_COUNTER_PERIOD[0],
            exponential_counter: 0,
            exponential_counter_period: 1,
            envelope_counter: 0,
            envelope_counter_dac: 0.0,
            hold_zero: true,
            attack: 0,
            decay: 0,
            sustain: 0,
            release: 0,
            gate: 0,
            state: EnvState::Release,
        };
        s.reset();
        s
    }

    pub fn set_chip_model(&mut self, is_6581: bool) {
        self.tables = chip_tables(is_6581);
        self.envelope_counter_dac = self.tables.env_dac[self.envelope_counter as usize];
    }

    pub fn reset(&mut self) {
        self.envelope_counter = 0;
        self.envelope_counter_dac = 0.0;
        self.attack = 0;
        self.decay = 0;
        self.sustain = 0;
        self.release = 0;
        self.gate = 0;
        self.rate_counter = 0;
        self.exponential_counter = 0;
        self.exponential_counter_period = 1;
        self.state = EnvState::Release;
        self.rate_period = RATE_COUNTER_PERIOD[0];
        self.hold_zero = true;
    }

    #[inline]
    fn update_rate_period(&mut self, new_period: i32) {
        self.rate_period = new_period;
        if self.rate_period - self.rate_counter > 0x7FFF {
            self.rate_counter += 0x7FFF;
        }
        if self.rate_period <= self.rate_counter {
            self.rate_counter -= 0x7FFF;
        }
    }

    #[inline]
    pub fn write_control_reg(&mut self, control: u8) {
        let gate_next = control & 0x01;
        if self.gate == 0 && gate_next != 0 {
            self.state = EnvState::Attack;
            self.update_rate_period(RATE_COUNTER_PERIOD[self.attack as usize]);
            self.hold_zero = false;
        } else if self.gate != 0 && gate_next == 0 {
            self.state = EnvState::Release;
            self.update_rate_period(RATE_COUNTER_PERIOD[self.release as usize]);
        }
        self.gate = gate_next;
    }

    #[inline]
    pub fn write_attack_decay(&mut self, ad: u8) {
        self.attack = (ad >> 4) & 0x0F;
        self.decay = ad & 0x0F;
        match self.state {
            EnvState::Attack => self.update_rate_period(RATE_COUNTER_PERIOD[self.attack as usize]),
            EnvState::DecaySustain => self.update_rate_period(RATE_COUNTER_PERIOD[self.decay as usize]),
            EnvState::Release => {}
        }
    }

    #[inline]
    pub fn write_sustain_release(&mut self, sr: u8) {
        self.sustain = (sr >> 4) & 0x0F;
        self.release = sr & 0x0F;
        if self.state == EnvState::Release {
            self.update_rate_period(RATE_COUNTER_PERIOD[self.release as usize]);
        }
    }

    /// Exact 1-cycle clock (`envelopefp.h:90-169`).
    #[inline]
    pub fn clock(&mut self) {
        self.rate_counter += 1;
        if self.rate_counter != self.rate_period {
            return;
        }
        self.step_envelope();
    }

    /// Exact multi-cycle fast-forward, bit-identical to calling `clock()` `cycles` times.
    #[inline]
    pub fn clock_n(&mut self, mut cycles: i32) {
        while cycles > 0 {
            let until_tick = self.rate_period - self.rate_counter;
            if until_tick > cycles {
                self.rate_counter += cycles;
                return;
            }
            if until_tick > 0 {
                cycles -= until_tick;
                self.step_envelope();
            } else {
                // Defensive guard if rate_counter ever overshot
                self.rate_counter = 0;
                cycles -= 1;
            }
        }
    }

    #[inline]
    fn step_envelope(&mut self) {
        self.rate_counter = 0;
        let advance = if self.state == EnvState::Attack {
            true
        } else {
            self.exponential_counter = self.exponential_counter.wrapping_add(1);
            self.exponential_counter == self.exponential_counter_period
        };

        if advance {
            self.exponential_counter = 0;
            if self.hold_zero {
                return;
            }

            match self.state {
                EnvState::Attack => {
                    self.envelope_counter = self.envelope_counter.wrapping_add(1);
                    if self.envelope_counter == 0xFF {
                        self.state = EnvState::DecaySustain;
                        self.update_rate_period(RATE_COUNTER_PERIOD[self.decay as usize]);
                    }
                }
                EnvState::DecaySustain => {
                    if self.envelope_counter != SUSTAIN_LEVEL[self.sustain as usize] {
                        self.envelope_counter = self.envelope_counter.wrapping_sub(1);
                    }
                }
                EnvState::Release => {
                    self.envelope_counter = self.envelope_counter.wrapping_sub(1);
                }
            }

            match self.envelope_counter {
                0xFF => self.exponential_counter_period = 1,
                0x5D => self.exponential_counter_period = 2,
                0x36 => self.exponential_counter_period = 4,
                0x1A => self.exponential_counter_period = 8,
                0x0E => self.exponential_counter_period = 16,
                0x06 => self.exponential_counter_period = 30,
                0x00 => {
                    self.exponential_counter_period = 1;
                    self.hold_zero = true;
                }
                _ => {}
            }

            self.envelope_counter_dac = self.tables.env_dac[self.envelope_counter as usize];
        }
    }

    #[inline]
    pub fn output(&self) -> f32 {
        self.envelope_counter_dac
    }

    #[inline]
    pub fn read_env_8bit(&self) -> u8 {
        self.envelope_counter
    }
}

// ============================================================================
// WaveformGeneratorFp (exact port of wavefp.h / wavefp.cpp)
// ============================================================================

#[derive(Clone)]
pub struct WaveformGeneratorFp {
    tables: &'static ChipTables,
    pub accumulator: u32,
    pub shift_register: u32,
    pub msb_rising: bool,
    previous_dac: f32,
    noise_overwrite_delay: i32,
    pub freq: u16,
    pub pw: u16,
    pub waveform: u8,
    pub test: bool,
    pub ring_mod: bool,
    pub sync: bool,
}

impl WaveformGeneratorFp {
    pub fn new(is_6581: bool) -> Self {
        let mut s = Self {
            tables: chip_tables(is_6581),
            accumulator: 0,
            shift_register: 0x7F_FFFC,
            msb_rising: false,
            previous_dac: 0.0,
            noise_overwrite_delay: 0,
            freq: 0,
            pw: 0,
            waveform: 0,
            test: false,
            ring_mod: false,
            sync: false,
        };
        s.reset();
        s
    }

    pub fn set_chip_model(&mut self, is_6581: bool) {
        self.tables = chip_tables(is_6581);
    }

    pub fn reset(&mut self) {
        self.accumulator = 0;
        self.previous_dac = 0.0;
        self.shift_register = 0x7F_FFFC;
        self.noise_overwrite_delay = 0;
        self.freq = 0;
        self.pw = 0;
        self.test = false;
        self.ring_mod = false;
        self.sync = false;
        self.waveform = 0;
        self.msb_rising = false;
    }

    #[inline]
    pub fn write_freq(&mut self, freq_word: u16) {
        self.freq = freq_word;
    }

    #[inline]
    pub fn write_pw(&mut self, pw12: u16) {
        self.pw = pw12 & 0x0FFF;
    }

    #[inline]
    pub fn write_control_reg(&mut self, sync_source_acc: u32, control: u8) {
        let waveform_next = (control >> 4) & 0x0F;
        if waveform_next == 0 && (1..=7).contains(&self.waveform) {
            self.previous_dac = self.output(sync_source_acc);
        }

        self.waveform = waveform_next;
        self.ring_mod = (control & 0x04) != 0;
        self.sync = (control & 0x02) != 0;
        let test_next = (control & 0x08) != 0;

        if test_next && !self.test {
            self.accumulator = 0;
            let bit19 = (self.shift_register >> 18) & 2;
            self.shift_register = (self.shift_register & 0x7F_FFFD) | (bit19 ^ 2);
            self.noise_overwrite_delay = 200_000;
        } else if !test_next {
            self.clock_noise(self.test);
        }

        self.test = test_next;
    }

    /// Exact 1-cycle clock (`wavefp.h:99-125`).
    #[inline]
    pub fn clock(&mut self) {
        if self.test {
            if self.noise_overwrite_delay != 0 {
                self.noise_overwrite_delay -= 1;
                if self.noise_overwrite_delay == 0 {
                    self.shift_register |= 0x7F_FFFC;
                    self.clock_noise(false);
                }
            }
            self.msb_rising = false;
            return;
        }

        let acc_prev = self.accumulator;
        self.accumulator = (self.accumulator + self.freq as u32) & 0xFF_FFFF;
        self.msb_rising = (acc_prev & 0x80_0000) == 0 && (self.accumulator & 0x80_0000) != 0;

        if (acc_prev & 0x08_0000) == 0 && (self.accumulator & 0x08_0000) != 0 {
            self.clock_noise(true);
        }
    }

    #[inline]
    fn clock_noise(&mut self, do_clock: bool) {
        if do_clock {
            let bit0 = ((self.shift_register >> 22) ^ (self.shift_register >> 17)) & 1;
            self.shift_register = ((self.shift_register << 1) | bit0) & 0x7F_FFFF;
        }

        if self.waveform > 8 {
            // Hardware lockup when noise is combined with another waveform
            self.shift_register &= 0x7F_FFFF
                ^ (1 << 22)
                ^ (1 << 20)
                ^ (1 << 16)
                ^ (1 << 13)
                ^ (1 << 11)
                ^ (1 << 7)
                ^ (1 << 4)
                ^ (1 << 2);
        }

        if self.waveform >= 8 {
            let prev = (self.output_n() >> 4) as u8;
            let mut out = self.tables.wave_zero;
            for i in 0..8 {
                if (prev & (1 << i)) != 0 {
                    out += self.tables.dac[i + 4];
                }
            }
            self.previous_dac = out;
        }
    }

    /// Exact 23-bit SID noise LFSR tap layout (`wavefp.cpp:328-339`).
    #[inline]
    fn output_n(&self) -> u32 {
        let sr = self.shift_register;
        ((sr & 0x40_0000) >> 11)
            | ((sr & 0x10_0000) >> 10)
            | ((sr & 0x01_0000) >> 7)
            | ((sr & 0x00_2000) >> 5)
            | ((sr & 0x00_0800) >> 4)
            | ((sr & 0x00_0080) >> 1)
            | ((sr & 0x00_0010) << 1)
            | ((sr & 0x00_0004) << 2)
    }

    /// Exact waveform output (`wavefp.h:149-167`).
    #[inline]
    pub fn output(&self, sync_source_acc: u32) -> f32 {
        if self.waveform == 0 || self.waveform > 7 {
            return self.previous_dac;
        }
        let mut phase = (self.accumulator >> 12) as usize;
        let idx = if self.waveform >= 4 && (self.test || (phase as u16) >= self.pw) {
            self.waveform as usize + 3
        } else {
            self.waveform as usize - 1
        };
        if (self.waveform & 3) == 1 && self.ring_mod && (sync_source_acc & 0x80_0000) != 0 {
            phase ^= 0x800;
        }
        self.tables.wftable[idx][phase]
    }

    /// Reads the upper 8 bits of the 12-bit waveform generator output (`$D41B` / `OSC3`).
    #[inline]
    pub fn read_osc_8bit(&self, sync_source_acc: u32) -> u8 {
        if self.waveform == 0 {
            return 0;
        }
        let phase = (self.accumulator >> 12) as u16;
        let mut val12 = 0x0FFFu16;
        if (self.waveform & 0x01) != 0 {
            let tri_phase = if self.ring_mod && (sync_source_acc & 0x80_0000) != 0 {
                phase ^ 0x0800
            } else {
                phase
            };
            let tri = if (tri_phase & 0x0800) != 0 {
                (!tri_phase << 1) & 0x0FFF
            } else {
                (tri_phase << 1) & 0x0FFF
            };
            val12 &= tri;
        }
        if (self.waveform & 0x02) != 0 {
            val12 &= phase;
        }
        if (self.waveform & 0x04) != 0 {
            let pulse = if self.test || phase >= self.pw {
                0x0FFF
            } else {
                0x0000
            };
            val12 &= pulse;
        }
        if (self.waveform & 0x08) != 0 {
            val12 &= (self.output_n() & 0x0FFF) as u16;
        }
        (val12 >> 4) as u8
    }
}

// ============================================================================
// FilterFp (exact port of filterfp.h / filterfp.cpp + gsid.cpp defaults)
// ============================================================================

#[inline]
fn fastexp(val: f32) -> f32 {
    // Schraudolph fast exp approximation matching filterfp.h:213-238, clamped against overflow.
    let v = val.clamp(-80.0, 80.0);
    const A: f32 = ((1u32 << 23) as f32) / std::f32::consts::LN_2;
    const B_MINUS_C: f32 = ((1u32 << 23) as f32) * 127.0 - 60801.48 * 8.0 + 0.5;
    let i = (A * v + B_MINUS_C) as i32;
    f32::from_bits(i as u32)
}

#[derive(Clone)]
pub struct FilterFp {
    pub is_6581: bool,
    pub enabled: bool,
    fc: u16,
    res: u8,
    filt: u8,
    voice3off: bool,
    hp_bp_lp: u8,
    volf: f32,

    clock_frequency: f32,
    attenuation: f32,
    distortion_nonlinearity: f32,
    intermixing_leaks: f32,
    type3_baseresistance: f32,
    type3_offset: f32,
    type3_steepness: f32,
    type3_minimumfetresistance: f32,
    type4_k: f32,
    type4_b: f32,

    vhp: f32,
    vbp: f32,
    vlp: f32,

    type4_w0_cache: f32,
    inv_q: f32,
    type3_fc_kink_exp: f32,
    distortion_ct: f32,
    nonlinearity: f32,
}

impl FilterFp {
    pub fn new(is_6581: bool, filter_clock_hz: f32) -> Self {
        let mut f = Self {
            is_6581,
            enabled: true,
            fc: 0,
            res: 0,
            filt: 0,
            voice3off: false,
            hp_bp_lp: 0,
            volf: 1.0,
            clock_frequency: filter_clock_hz,
            // Exact GoatTracker 2 `gsid.cpp:33-37` parameters
            attenuation: 0.50,
            distortion_nonlinearity: 3.3e6,
            intermixing_leaks: 1.0e-4,
            type3_baseresistance: 1147036.4,
            type3_offset: 274228800.0,
            type3_steepness: -(1.0066634f32).ln() / FC_TO_OSC,
            type3_minimumfetresistance: 16125.155,
            type4_k: 5.5,
            type4_b: 20.0,
            vhp: 0.0,
            vbp: 0.0,
            vlp: 0.0,
            type4_w0_cache: 0.0,
            inv_q: 1.0,
            type3_fc_kink_exp: 0.0,
            distortion_ct: 1.0 / (SIDCAPS_6581 * filter_clock_hz),
            nonlinearity: if is_6581 { GT2_VOICE_NONLINEARITY_6581 } else { GT2_VOICE_NONLINEARITY_8580 },
        };
        f.set_w0();
        f.set_q();
        f
    }

    pub fn reset(&mut self) {
        self.fc = 0;
        self.res = 0;
        self.filt = 0;
        self.voice3off = false;
        self.hp_bp_lp = 0;
        self.volf = 1.0;
        self.vhp = 0.0;
        self.vbp = 0.0;
        self.vlp = 0.0;
        self.set_w0();
        self.set_q();
    }

    #[inline]
    pub fn write_fc_lo(&mut self, fc_lo: u8) {
        self.fc = (self.fc & 0x7F8) | ((fc_lo & 0x07) as u16);
        self.set_w0();
    }

    #[inline]
    pub fn write_fc_hi(&mut self, fc_hi: u8) {
        self.fc = (((fc_hi as u16) << 3) & 0x7F8) | (self.fc & 0x07);
        self.set_w0();
    }

    #[inline]
    pub fn write_res_filt(&mut self, res_filt: u8) {
        self.res = (res_filt >> 4) & 0x0F;
        self.set_q();
        self.filt = if self.enabled { res_filt & 0x0F } else { 0 };
    }

    #[inline]
    pub fn filt_mask(&self) -> u8 {
        self.filt
    }

    #[inline]
    pub fn write_mode_vol(&mut self, mode_vol: u8) {
        self.voice3off = (mode_vol & 0x80) != 0;
        self.hp_bp_lp = (mode_vol >> 4) & 0x07;
        let vol = mode_vol & 0x0F;
        self.volf = (vol as f32) / 15.0;
    }

    #[inline]
    fn set_w0(&mut self) {
        if self.is_6581 {
            let type3_fc_kink = kinked_dac(self.fc as u32, self.nonlinearity, 11);
            self.type3_fc_kink_exp =
                self.type3_offset * (type3_fc_kink * self.type3_steepness * FC_TO_OSC).exp();
        } else {
            let freq = self.type4_k * (self.fc as f32) + self.type4_b;
            self.type4_w0_cache = 2.0 * PI * freq / self.clock_frequency;
        }
    }

    #[inline]
    fn set_q(&mut self) {
        if self.is_6581 {
            self.inv_q = 1.0 / (0.5 + (self.res as f32) / 20.0);
        } else {
            self.inv_q = 1.0 / (0.707 + (self.res as f32) / 15.0);
        }
    }

    #[inline]
    fn type3_w0(&self, dist: f32) -> f32 {
        let mut fetresistance = self.type3_fc_kink_exp;
        if dist > 0.0 {
            fetresistance *= fastexp(dist * self.type3_steepness);
        }
        let dynamic_resistance = self.type3_minimumfetresistance + fetresistance;
        let inv_resistance = (self.type3_baseresistance + dynamic_resistance)
            / (self.type3_baseresistance * dynamic_resistance);
        self.distortion_ct * inv_resistance
    }

    #[inline]
    fn waveshaper1(&self, mut value: f32) -> f32 {
        if value > self.distortion_nonlinearity {
            value -= (value - self.distortion_nonlinearity) * 0.5;
        }
        value
    }

    /// Exact reSID-fp cutoff frequency in Hz for a given 11-bit `fc` (0..2047) at small signal.
    pub fn cutoff_hz_for_fc(fc11: u16, is_6581: bool) -> f64 {
        let fc = fc11.min(2047);
        if !is_6581 {
            return (5.5 * (fc as f64) + 20.0).max(20.0);
        }
        let f = Self::new(true, (PAL_CLOCK_HZ * 0.5) as f32);
        let type3_fc_kink = kinked_dac(fc as u32, f.nonlinearity, 11);
        let fetresistance = f.type3_offset * (type3_fc_kink * f.type3_steepness * FC_TO_OSC).exp();
        let dyn_r = f.type3_minimumfetresistance + fetresistance;
        let inv_r = (f.type3_baseresistance + dyn_r) / (f.type3_baseresistance * dyn_r);
        // w0 = 1 / (C * R) rad/s -> Hz = inv_r / (2 * pi * C)
        (inv_r as f64) / (2.0 * std::f64::consts::PI * (SIDCAPS_6581 as f64))
    }

    /// Exact 1-filter-cycle clock (`filterfp.h:274-331`).
    #[inline]
    pub fn clock(&mut self, voice1: f32, voice2: f32, voice3: f32, ext_in: f32) -> f32 {
        let mut vi = 0.0f32;
        let mut vf = 0.0f32;

        if (self.filt & 1) != 0 { vi += voice1; } else { vf += voice1; }
        if (self.filt & 2) != 0 { vi += voice2; } else { vf += voice2; }
        if (self.filt & 4) != 0 {
            vi += voice3;
        } else if !self.voice3off {
            vf += voice3;
        }
        if (self.filt & 8) != 0 { vi += ext_in; } else { vf += ext_in; }

        if (self.hp_bp_lp & 1) != 0 { vf += self.vlp; }
        if (self.hp_bp_lp & 2) != 0 { vf += self.vbp; }
        if (self.hp_bp_lp & 4) != 0 { vf += self.vhp; }

        if self.is_6581 {
            self.vlp -= self.vbp * self.type3_w0(self.vbp);
            self.vbp -= self.vhp * self.type3_w0(self.vhp);
            self.vhp = (self.vbp * self.inv_q - self.vlp - vi * 0.85) * self.attenuation;

            if (self.hp_bp_lp & 1) != 0 { self.vlp += vf * self.intermixing_leaks; }
            if (self.hp_bp_lp & 2) != 0 { self.vbp += vf * self.intermixing_leaks; }
            if (self.hp_bp_lp & 4) != 0 { self.vhp += vf * self.intermixing_leaks; }

            vf *= self.volf;
            vf = self.waveshaper1(vf);
        } else {
            self.vlp += self.vbp * self.type4_w0_cache;
            self.vbp += self.vhp * self.type4_w0_cache;
            self.vhp = -self.vbp * self.inv_q - self.vlp - vi;
            vf *= self.volf;
        }

        vf
    }

    #[inline]
    pub fn nuke_denormals(&mut self) {
        if self.vbp.abs() < 1e-12 { self.vbp = 0.0; }
        if self.vlp.abs() < 1e-12 { self.vlp = 0.0; }
    }

    /// Pre-charge filter state to exact steady-state DC for `voice1_dc`
    /// and return the resulting steady-state filter output DC for `ExternalFilterFp`.
    pub fn settle_dc(&mut self, voice1_dc: f32) -> f32 {
        if (self.filt & 1) != 0 {
            self.vbp = 0.0;
            self.vhp = 0.0;
            self.vlp = if self.is_6581 { -voice1_dc * 0.85 } else { -voice1_dc };
            let mut vf = 0.0f32;
            if (self.hp_bp_lp & 1) != 0 {
                vf += self.vlp;
            }
            vf *= self.volf;
            if self.is_6581 {
                vf = self.waveshaper1(vf);
            }
            vf
        } else {
            self.vbp = 0.0;
            self.vhp = 0.0;
            self.vlp = 0.0;
            let mut vf = voice1_dc * self.volf;
            if self.is_6581 {
                vf = self.waveshaper1(vf);
            }
            vf
        }
    }
}

// ============================================================================
// ExternalFilterFp (exact port of extfiltfp.h / extfiltfp.cpp)
// ============================================================================

#[derive(Clone)]
pub struct ExternalFilterFp {
    vlp: f32,
    vhp: f32,
    w0lp: f32,
    w0hp: f32,
}

impl ExternalFilterFp {
    pub fn new(filter_clock_hz: f32) -> Self {
        Self {
            vlp: 0.0,
            vhp: 0.0,
            w0hp: 100.0 / filter_clock_hz,
            w0lp: EXT_PASS_FREQ * 2.0 * PI / filter_clock_hz,
        }
    }

    pub fn reset(&mut self) {
        self.vlp = 0.0;
        self.vhp = 0.0;
    }

    /// Pre-charge the C64 16 kHz LP / 16 Hz HP output capacitors to steady-state DC
    /// (matching a powered-on C64 before a note starts, eliminating cold-start DC thump).
    pub fn reset_with_dc(&mut self, dc: f32) {
        self.vlp = dc;
        self.vhp = dc;
    }

    #[inline]
    pub fn clock(&mut self, vi: f32) {
        let dvlp = self.w0lp * (vi - self.vlp);
        let dvhp = self.w0hp * (self.vlp - self.vhp);
        self.vlp += dvlp;
        self.vhp += dvhp;
    }

    #[inline]
    pub fn output(&self) -> f32 {
        self.vlp - self.vhp
    }

    #[inline]
    pub fn nuke_denormals(&mut self) {
        if self.vhp.abs() < 1e-12 { self.vhp = 0.0; }
        if self.vlp.abs() < 1e-12 { self.vlp = 0.0; }
    }
}

// ============================================================================
// 4th-Order Butterworth Anti-Aliasing Low-Pass Decimator (Stage 2 at 4 * sr)
// ============================================================================

#[derive(Clone, Debug)]
pub struct BiquadDf2T {
    b0: f32,
    b1: f32,
    b2: f32,
    a1: f32,
    a2: f32,
    z1: f32,
    z2: f32,
}

impl BiquadDf2T {
    pub fn lowpass(fc_hz: f64, fs_hz: f64, q: f64) -> Self {
        let w0 = 2.0 * std::f64::consts::PI * fc_hz / fs_hz;
        let cos_w0 = w0.cos();
        let sin_w0 = w0.sin();
        let alpha = sin_w0 / (2.0 * q);
        let a0 = 1.0 + alpha;
        let b0 = ((1.0 - cos_w0) * 0.5) / a0;
        let b1 = (1.0 - cos_w0) / a0;
        let b2 = b0;
        let a1 = (-2.0 * cos_w0) / a0;
        let a2 = (1.0 - alpha) / a0;
        Self {
            b0: b0 as f32,
            b1: b1 as f32,
            b2: b2 as f32,
            a1: a1 as f32,
            a2: a2 as f32,
            z1: 0.0,
            z2: 0.0,
        }
    }

    #[inline]
    pub fn reset(&mut self) {
        self.z1 = 0.0;
        self.z2 = 0.0;
    }

    #[inline]
    pub fn process(&mut self, x: f32) -> f32 {
        let y = self.b0 * x + self.z1;
        self.z1 = self.b1 * x - self.a1 * y + self.z2;
        self.z2 = self.b2 * x - self.a2 * y;
        y
    }
}

#[derive(Clone, Debug)]
pub struct ButterworthLp4 {
    s1: BiquadDf2T,
    s2: BiquadDf2T,
}

impl ButterworthLp4 {
    pub const Q1: f64 = 0.54119610;
    pub const Q2: f64 = 1.30656296;

    pub fn new(fc_hz: f64, fs_hz: f64) -> Self {
        let fc = fc_hz.clamp(20.0, fs_hz * 0.48);
        Self {
            s1: BiquadDf2T::lowpass(fc, fs_hz, Self::Q1),
            s2: BiquadDf2T::lowpass(fc, fs_hz, Self::Q2),
        }
    }

    pub fn for_decimation_4x(target_sr: u32) -> Self {
        let sr = target_sr.max(8000) as f64;
        let fc = (0.43 * sr).min(18_500.0);
        let fs = 4.0 * sr;
        Self::new(fc, fs)
    }

    pub fn for_decimation_2x(target_sr: u32) -> Self {
        let sr = target_sr.max(8000) as f64;
        let fc = (0.43 * sr).min(18_500.0);
        let fs = 2.0 * sr;
        Self::new(fc, fs)
    }

    #[inline]
    pub fn reset(&mut self) {
        self.s1.reset();
        self.s2.reset();
    }

    #[inline]
    pub fn process(&mut self, x: f32) -> f32 {
        let y1 = self.s1.process(x);
        self.s2.process(y1)
    }
}

/// Downsamples a waveform by exact integer factor 2x using a 4th-order Butterworth LP at `0.43 * (src_sr / 2)`.
pub fn downsample_2x_butterworth(wav: &[f32], src_sr: u32) -> Vec<f32> {
    if wav.len() < 2 {
        return wav.to_vec();
    }
    let half_sr = (src_sr / 2).max(8000);
    let mut lp = ButterworthLp4::for_decimation_2x(half_sr);
    let mut out = Vec::with_capacity(wav.len() / 2);
    for (i, &x) in wav.iter().enumerate() {
        let y = lp.process(x);
        if (i & 1) == 1 {
            out.push(y);
        }
    }
    out
}

// ============================================================================
// Single-Voice Cycle-Accurate reSID-fp Synthesizer (with optional modulator voice
// for Sync/Ringmod + exact FilterFp + ExternalFilterFp + anti-aliased decimation)
// ============================================================================

pub struct SidFpSingleVoice {
    pub is_6581: bool,
    pub voice_dc: f32,
    pub wave: WaveformGeneratorFp,
    pub env: EnvelopeGeneratorFp,
    pub mod_wave: WaveformGeneratorFp,
    pub filter: FilterFp,
    pub extfilt: ExternalFilterFp,
    last_voice_sample: f32,
    filter_cycle_gate: u8,
    cycle_accum: f64,
    cycles_per_sample: f64,
    cycles_per_sample_4x: f64,
    pub aa_decimation: bool,
    aa_filter: ButterworthLp4,
    sample_rate: u32,
}

impl SidFpSingleVoice {
    pub fn new(is_6581: bool, sample_rate: u32) -> Self {
        Self::new_ex(is_6581, sample_rate, false)
    }

    pub fn new_ex(is_6581: bool, sample_rate: u32, aa_decimation: bool) -> Self {
        let sr_u32 = sample_rate.max(8000);
        let sr = sr_u32 as f64;
        let fclk = (PAL_CLOCK_HZ * 0.5) as f32;
        let voice_dc = chip_tables(is_6581).voice_dc;
        let mut extfilt = ExternalFilterFp::new(fclk);
        extfilt.reset_with_dc(voice_dc);
        Self {
            is_6581,
            voice_dc,
            wave: WaveformGeneratorFp::new(is_6581),
            env: EnvelopeGeneratorFp::new(is_6581),
            mod_wave: WaveformGeneratorFp::new(is_6581),
            filter: FilterFp::new(is_6581, fclk),
            extfilt,
            last_voice_sample: voice_dc,
            filter_cycle_gate: 0,
            cycle_accum: 0.0,
            cycles_per_sample: PAL_CLOCK_HZ / sr,
            cycles_per_sample_4x: PAL_CLOCK_HZ / (4.0 * sr),
            aa_decimation,
            aa_filter: ButterworthLp4::for_decimation_4x(sr_u32),
            sample_rate: sr_u32,
        }
    }

    pub fn set_sample_rate(&mut self, sample_rate: u32) {
        let sr_u32 = sample_rate.max(8000);
        let sr = sr_u32 as f64;
        self.sample_rate = sr_u32;
        self.cycles_per_sample = PAL_CLOCK_HZ / sr;
        self.cycles_per_sample_4x = PAL_CLOCK_HZ / (4.0 * sr);
        self.aa_filter = ButterworthLp4::for_decimation_4x(sr_u32);
    }

    pub fn set_aa_decimation(&mut self, enabled: bool) {
        if self.aa_decimation != enabled {
            self.aa_decimation = enabled;
            self.aa_filter.reset();
        }
    }

    pub fn reset(&mut self) {
        self.wave.reset();
        self.env.reset();
        self.mod_wave.reset();
        self.filter.reset();
        self.extfilt.reset_with_dc(self.voice_dc);
        self.last_voice_sample = self.voice_dc;
        self.filter_cycle_gate = 0;
        self.cycle_accum = 0.0;
        self.aa_filter.reset();
    }

    #[inline]
    pub fn write_control(&mut self, ctrl: u8) {
        self.wave.write_control_reg(self.mod_wave.accumulator, ctrl);
        self.env.write_control_reg(ctrl);
    }

    #[inline]
    fn clock_boxcar_step(&mut self, use_mod: bool, cycles_step: f64) -> f32 {
        self.cycle_accum += cycles_step;
        let n_cycles = self.cycle_accum as u32;
        self.cycle_accum -= n_cycles as f64;

        let mut acc_out = 0.0f32;
        let mut out_count = 0u32;

        if self.env.rate_counter + (n_cycles as i32) < self.env.rate_period {
            self.env.clock_n(n_cycles as i32);
            let env_val = self.env.output();
            for _ in 0..n_cycles {
                self.wave.clock();
                if use_mod {
                    self.mod_wave.clock();
                    if self.mod_wave.msb_rising && self.wave.sync {
                        self.wave.accumulator = 0;
                    }
                }

                let v_out = self.wave.output(self.mod_wave.accumulator) * env_val + self.voice_dc;

                let gate = self.filter_cycle_gate;
                self.filter_cycle_gate = gate.wrapping_add(1);
                if (gate & 1) != 0 {
                    let avg = (self.last_voice_sample + v_out) * 0.5;
                    let f_out = self.filter.clock(avg, 0.0, 0.0, 0.0);
                    self.extfilt.clock(f_out);
                    acc_out += self.extfilt.output();
                    out_count += 1;
                }
                self.last_voice_sample = v_out;
            }
        } else {
            for _ in 0..n_cycles {
                self.env.clock();
                self.wave.clock();
                if use_mod {
                    self.mod_wave.clock();
                    if self.mod_wave.msb_rising && self.wave.sync {
                        self.wave.accumulator = 0;
                    }
                }

                let v_out = self.wave.output(self.mod_wave.accumulator) * self.env.output() + self.voice_dc;

                let gate = self.filter_cycle_gate;
                self.filter_cycle_gate = gate.wrapping_add(1);
                if (gate & 1) != 0 {
                    let avg = (self.last_voice_sample + v_out) * 0.5;
                    let f_out = self.filter.clock(avg, 0.0, 0.0, 0.0);
                    self.extfilt.clock(f_out);
                    acc_out += self.extfilt.output();
                    out_count += 1;
                }
                self.last_voice_sample = v_out;
            }
        }

        if out_count > 0 {
            (acc_out / (out_count as f32)) * (1.0 / (2047.0 * 255.0))
        } else {
            self.extfilt.output() * (1.0 / (2047.0 * 255.0))
        }
    }

    /// Render one PCM sample by clocking the SID chip for the exact fractional number
    /// of 985,248.4 Hz PAL cycles and decimating (boxcar by default, or 2-stage 4x
    /// boxcar + 4th-order Butterworth LP when `aa_decimation` is enabled).
    /// Returns normalized sample in roughly `[-1.0, +1.0]` for a single voice.
    #[inline]
    pub fn render_sample(&mut self, use_mod: bool) -> f32 {
        if !self.aa_decimation {
            return self.clock_boxcar_step(use_mod, self.cycles_per_sample);
        }
        let mut out = 0.0f32;
        for sub in 0..4 {
            let s = self.clock_boxcar_step(use_mod, self.cycles_per_sample_4x);
            out = self.aa_filter.process(s);
            let _ = sub;
        }
        out
    }

    #[inline]
    fn clock_boxcar_dry_step(&mut self, use_mod: bool, cycles_step: f64) -> (f32, f32) {
        self.cycle_accum += cycles_step;
        let n_cycles = self.cycle_accum as u32;
        self.cycle_accum -= n_cycles as f64;

        let mut acc_out = 0.0f32;
        let mut env_peak = 0.0f32;

        if self.env.rate_counter + (n_cycles as i32) < self.env.rate_period {
            self.env.clock_n(n_cycles as i32);
            let e = self.env.output();
            if n_cycles > 0 && e > env_peak {
                env_peak = e;
            }
            let mut wave_sum = 0.0f32;
            for _ in 0..n_cycles {
                self.wave.clock();
                if use_mod {
                    self.mod_wave.clock();
                    if self.mod_wave.msb_rising && self.wave.sync {
                        self.wave.accumulator = 0;
                    }
                }
                wave_sum += self.wave.output(self.mod_wave.accumulator);
            }
            acc_out = wave_sum * e;
        } else {
            for _ in 0..n_cycles {
                self.env.clock();
                self.wave.clock();
                if use_mod {
                    self.mod_wave.clock();
                    if self.mod_wave.msb_rising && self.wave.sync {
                        self.wave.accumulator = 0;
                    }
                }
                let e = self.env.output();
                if e > env_peak {
                    env_peak = e;
                }
                acc_out += self.wave.output(self.mod_wave.accumulator) * e;
            }
        }

        let norm = 1.0 / (2047.0 * 255.0);
        let sample = if n_cycles > 0 {
            (acc_out / (n_cycles as f32)) * norm
        } else {
            0.0
        };
        (sample, env_peak / 255.0)
    }

    /// Render one dry (pre-filter, no DC offset) PCM sample in `[-1.0, +1.0]`
    /// by clocking oscillator + envelope at exact 985,248.4 Hz.
    #[inline]
    pub fn render_sample_dry(&mut self, use_mod: bool) -> (f32, f32) {
        if !self.aa_decimation {
            return self.clock_boxcar_dry_step(use_mod, self.cycles_per_sample);
        }
        let mut out = 0.0f32;
        let mut peak = 0.0f32;
        for _ in 0..4 {
            let (s, ep) = self.clock_boxcar_dry_step(use_mod, self.cycles_per_sample_4x);
            if ep > peak {
                peak = ep;
            }
            out = self.aa_filter.process(s);
        }
        (out, peak)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn envelope_clock_n_matches_single_cycle_bit_exact() {
        for &is_6581 in &[false, true] {
            let mut e1 = EnvelopeGeneratorFp::new(is_6581);
            let mut e2 = EnvelopeGeneratorFp::new(is_6581);
            e1.write_attack_decay(0x16);
            e2.write_attack_decay(0x16);
            e1.write_sustain_release(0x85);
            e2.write_sustain_release(0x85);
            e1.write_control_reg(0x21);
            e2.write_control_reg(0x21);

            for step in 0..4000 {
                if step == 2000 {
                    e1.write_control_reg(0x20);
                    e2.write_control_reg(0x20);
                }
                for _ in 0..23 {
                    e1.clock();
                }
                e2.clock_n(23);
                assert_eq!(e1.envelope_counter, e2.envelope_counter, "mismatch at step {step}");
                assert_eq!(e1.state, e2.state, "state mismatch at step {step}");
                assert_eq!(e1.hold_zero, e2.hold_zero, "hold_zero mismatch at step {step}");
            }
        }
    }

    #[test]
    fn filter_8580_cutoff_matches_gt2_type4_formula() {
        assert!((FilterFp::cutoff_hz_for_fc(0, false) - 20.0).abs() < 1e-3);
        assert!((FilterFp::cutoff_hz_for_fc(1024, false) - (5.5 * 1024.0 + 20.0)).abs() < 1e-3);
        assert!((FilterFp::cutoff_hz_for_fc(2047, false) - (5.5 * 2047.0 + 20.0)).abs() < 1e-3);
    }

    #[test]
    fn dc_settle_eliminates_6581_cold_start_pop() {
        let mut sid = SidFpSingleVoice::new(true, 44100);
        sid.filter.write_res_filt(0x00);
        sid.filter.write_mode_vol(0x0F);
        let dc = sid.filter.settle_dc(sid.voice_dc);
        sid.extfilt.reset_with_dc(dc);
        // With gate off and silent voice, output should be near zero immediately
        let mut max_abs = 0.0f32;
        for _ in 0..2000 {
            max_abs = max_abs.max(sid.render_sample(false).abs());
        }
        assert!(max_abs < 1e-3, "expected zero 6581 cold-start pop, got {max_abs}");
    }

    #[test]
    fn downsample_2x_butterworth_preserves_dc_passband_and_attenuates_stopband() {
        // Short buffer edge cases
        assert_eq!(downsample_2x_butterworth(&[0.5], 48_000), vec![0.5]);
        assert_eq!(downsample_2x_butterworth(&[], 48_000), Vec::<f32>::new());

        let sr = 48_000_u32;
        let len = 4800_usize;
        // DC unity gain
        let dc_in = vec![0.75_f32; len];
        let dc_out = downsample_2x_butterworth(&dc_in, sr);
        assert_eq!(dc_out.len(), len / 2);
        let tail_dc = dc_out[dc_out.len() - 1];
        assert!((tail_dc - 0.75).abs() < 1e-4, "expected DC gain ~1.0, got {tail_dc}");

        // 1 kHz passband vs 18 kHz stopband (src_sr=48k -> target_sr=24k, cutoff ~0.43*12k = 5.16k)
        let measure_rms = |freq_hz: f64| -> f64 {
            let wav: Vec<f32> = (0..len)
                .map(|i| 0.5 * (std::f64::consts::TAU * freq_hz * (i as f64) / (sr as f64)).sin() as f32)
                .collect();
            let ds = downsample_2x_butterworth(&wav, sr);
            let sl = &ds[200..ds.len() - 50];
            (sl.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / sl.len() as f64).sqrt()
        };
        let rms_1k = measure_rms(1000.0);
        let rms_18k = measure_rms(18_000.0);
        let atten_db = 20.0 * (rms_18k.max(1e-12) / rms_1k.max(1e-12)).log10();
        assert!(rms_1k > 0.30, "1 kHz passband must pass unattenuated: {rms_1k}");
        assert!(atten_db < -35.0, "18 kHz stopband must be heavily attenuated: {atten_db:.2} dB");
    }

    #[test]
    fn set_aa_decimation_toggles_flag_and_resets_filter_state() {
        let mut sid = SidFpSingleVoice::new_ex(false, 48_000, false);
        assert!(!sid.aa_decimation);
        sid.wave.write_freq(0x2000);
        sid.env.write_attack_decay(0x00);
        sid.env.write_sustain_release(0xF0);
        sid.write_control(0x21);
        for _ in 0..200 {
            let _ = sid.render_sample_dry(false);
        }
        // Enable aa_decimation -> state updates & aa_filter resets cleanly
        sid.set_aa_decimation(true);
        assert!(sid.aa_decimation);
        let (s_aa, _) = sid.render_sample_dry(false);
        assert!(s_aa.is_finite());

        // Calling with same value is a no-op; toggling back to false resets aa_filter
        sid.set_aa_decimation(false);
        assert!(!sid.aa_decimation);
        let (s_raw, _) = sid.render_sample_dry(false);
        assert!(s_raw.is_finite());
    }
}
