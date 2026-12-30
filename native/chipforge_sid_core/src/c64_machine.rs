//! Minimal cleanroom C64 hardware environment (memory map, `$01` banking, VIC-II,
//! CIA1/CIA2 timers, IRQ/NMI, and 1–3 SID address decoding) for PSID/RSID playback.

use crate::cpu6510::{Cpu6510, CpuBus, FLAG_I, FLAG_U};
use crate::resid_fp::{NTSC_CLOCK_HZ, PAL_CLOCK_HZ};
use crate::sid_parser::{ParsedSidHeader, SidFormat};
use crate::stateful_chip::StatefulSidChip;

/// Virtual return address outside normal song code (inside cleanroom KERNAL ROM range)
/// used as the return sentinel for `init` and `play` subroutines.
const SENTINEL_PC: u16 = 0xFE00;
const MAX_INIT_CYCLES: u64 = 5_000_000;
const MAX_PLAY_CYCLES: u32 = 40_000;

#[derive(Clone, Debug)]
pub struct Cia {
    timer_a: u16,
    latch_a: u16,
    cra: u8,
    timer_b: u16,
    latch_b: u16,
    crb: u8,
    icr_data: u8,
    icr_mask: u8,
    pub irq_line: bool,
    pub timer_a_underflowed: bool,
    pra: u8,
    prb: u8,
    ddra: u8,
    ddrb: u8,
}

impl Cia {
    pub fn new(default_latch_a: u16, enable_ta_irq: bool) -> Self {
        Self {
            timer_a: default_latch_a,
            latch_a: default_latch_a,
            cra: 0x01, // Timer A continuous start
            timer_b: 0xFFFF,
            latch_b: 0xFFFF,
            crb: 0x00,
            icr_data: 0x00,
            icr_mask: if enable_ta_irq { 0x01 } else { 0x00 },
            irq_line: false,
            timer_a_underflowed: false,
            pra: 0xFF,
            prb: 0xFF,
            ddra: 0x00,
            ddrb: 0x00,
        }
    }

    #[inline]
    fn update_irq(&mut self) {
        if (self.icr_data & self.icr_mask & 0x1F) != 0 {
            self.icr_data |= 0x80;
            self.irq_line = true;
        }
    }

    pub fn read(&mut self, reg: u8) -> u8 {
        match reg & 0x0F {
            0x00 => self.pra,
            0x01 => self.prb,
            0x02 => self.ddra,
            0x03 => self.ddrb,
            0x04 => self.timer_a as u8,
            0x05 => (self.timer_a >> 8) as u8,
            0x06 => self.timer_b as u8,
            0x07 => (self.timer_b >> 8) as u8,
            0x0D => {
                let v = self.icr_data;
                self.icr_data = 0;
                self.irq_line = false;
                v
            }
            0x0E => self.cra,
            0x0F => self.crb,
            _ => 0,
        }
    }

    pub fn write(&mut self, reg: u8, val: u8) {
        match reg & 0x0F {
            0x00 => self.pra = val,
            0x01 => self.prb = val,
            0x02 => self.ddra = val,
            0x03 => self.ddrb = val,
            0x04 => self.latch_a = (self.latch_a & 0xFF00) | val as u16,
            0x05 => {
                self.latch_a = (self.latch_a & 0x00FF) | ((val as u16) << 8);
                if (self.cra & 0x01) == 0 {
                    self.timer_a = self.latch_a;
                }
            }
            0x06 => self.latch_b = (self.latch_b & 0xFF00) | val as u16,
            0x07 => {
                self.latch_b = (self.latch_b & 0x00FF) | ((val as u16) << 8);
                if (self.crb & 0x01) == 0 {
                    self.timer_b = self.latch_b;
                }
            }
            0x0D => {
                if (val & 0x80) != 0 {
                    self.icr_mask |= val & 0x1F;
                } else {
                    self.icr_mask &= !(val & 0x1F);
                }
                self.update_irq();
            }
            0x0E => {
                if (val & 0x10) != 0 {
                    self.timer_a = self.latch_a;
                }
                self.cra = val & 0xEF;
            }
            0x0F => {
                if (val & 0x10) != 0 {
                    self.timer_b = self.latch_b;
                }
                self.crb = val & 0xEF;
            }
            _ => {}
        }
    }

    pub fn clock(&mut self, cycles: u32) -> bool {
        self.timer_a_underflowed = false;
        let mut ta_uf_count = 0u32;

        if (self.cra & 0x01) != 0 && (self.cra & 0x20) == 0 {
            let mut rem = cycles;
            let period = self.latch_a.max(1) as u32;
            while rem > 0 {
                let cur = self.timer_a as u32;
                if rem >= cur.max(1) && cur <= rem {
                    rem -= cur.max(1);
                    ta_uf_count += 1;
                    self.timer_a_underflowed = true;
                    self.icr_data |= 0x01;
                    self.timer_a = period as u16;
                    if (self.cra & 0x08) != 0 {
                        self.cra &= !0x01;
                        break;
                    }
                } else {
                    self.timer_a = (cur - rem) as u16;
                    rem = 0;
                }
            }
        }

        if (self.crb & 0x01) != 0 {
            let dec = match (self.crb >> 5) & 0x03 {
                0 => cycles,
                2 => ta_uf_count,
                _ => 0,
            };
            if dec > 0 {
                let mut rem = dec;
                let period = self.latch_b.max(1) as u32;
                while rem > 0 {
                    let cur = self.timer_b as u32;
                    if rem >= cur.max(1) && cur <= rem {
                        rem -= cur.max(1);
                        self.icr_data |= 0x02;
                        self.timer_b = period as u16;
                        if (self.crb & 0x08) != 0 {
                            self.crb &= !0x01;
                            break;
                        }
                    } else {
                        self.timer_b = (cur - rem) as u16;
                        rem = 0;
                    }
                }
            }
        }

        if (self.icr_data & 0x03) != 0 {
            self.update_irq();
        }
        self.timer_a_underflowed
    }
}

#[derive(Clone, Debug)]
pub struct Vic2 {
    pub is_ntsc: bool,
    pub line: u16,
    pub cycle_in_line: u16,
    pub raster_cmp: u16,
    pub ctrl1: u8,
    pub irq_status: u8,
    pub irq_enable: u8,
    pub vbi_triggered: bool,
    pub irq_line: bool,
}

impl Vic2 {
    pub fn new(is_ntsc: bool) -> Self {
        Self {
            is_ntsc,
            line: 0,
            cycle_in_line: 0,
            raster_cmp: 0,
            ctrl1: 0x1B,
            irq_status: 0,
            irq_enable: 0,
            vbi_triggered: false,
            irq_line: false,
        }
    }

    #[inline]
    fn lines_per_frame(&self) -> u16 {
        if self.is_ntsc { 263 } else { 312 }
    }

    #[inline]
    fn cycles_per_line(&self) -> u16 {
        if self.is_ntsc { 65 } else { 63 }
    }

    #[inline]
    fn update_irq(&mut self) {
        self.irq_line = (self.irq_status & self.irq_enable & 0x0F) != 0;
        if self.irq_line {
            self.irq_status |= 0x80;
        } else {
            self.irq_status &= 0x7F;
        }
    }

    pub fn read(&self, reg: u8) -> u8 {
        match reg & 0x3F {
            0x11 => (self.ctrl1 & 0x7F) | (((self.line >> 8) as u8) << 7),
            0x12 => self.line as u8,
            0x19 => self.irq_status | 0x70,
            0x1A => self.irq_enable | 0xF0,
            _ => 0xFF,
        }
    }

    pub fn write(&mut self, reg: u8, val: u8) {
        match reg & 0x3F {
            0x11 => {
                self.ctrl1 = val & 0x7F;
                self.raster_cmp = (self.raster_cmp & 0x00FF) | (((val >> 7) as u16) << 8);
            }
            0x12 => {
                self.raster_cmp = (self.raster_cmp & 0x0100) | val as u16;
            }
            0x19 => {
                self.irq_status &= !(val & 0x0F);
                self.update_irq();
            }
            0x1A => {
                self.irq_enable = val & 0x0F;
                self.update_irq();
            }
            _ => {}
        }
    }

    pub fn clock(&mut self, cycles: u32) {
        self.vbi_triggered = false;
        let cpl = self.cycles_per_line() as u32;
        let lpf = self.lines_per_frame();
        let mut cyc = self.cycle_in_line as u32 + cycles;
        while cyc >= cpl {
            cyc -= cpl;
            self.line = (self.line + 1) % lpf;
            if self.line == 0 {
                self.vbi_triggered = true;
            }
            if self.line == self.raster_cmp {
                self.irq_status |= 0x01;
                self.update_irq();
            }
        }
        self.cycle_in_line = cyc as u16;
    }
}

/// Cleanroom C64 KERNAL ROM stub table (no copyrighted ROM dumps).
fn read_kernal_rom(addr: u16) -> u8 {
    match addr {
        // $EA31: increment jiffy clock ($A2/$A1/$A0), ack CIA1 ($DC0D), restore regs, RTI
        0xEA31..=0xEA43 => [
            0xE6, 0xA2, 0xD0, 0x06, 0xE6, 0xA1, 0xD0, 0x02, 0xE6, 0xA0,
            0xAD, 0x0D, 0xDC, 0x68, 0xA8, 0x68, 0xAA, 0x68, 0x40,
        ][(addr - 0xEA31) as usize],
        // $EA81: PLA; TAY; PLA; TAX; PLA; RTI
        0xEA81..=0xEA86 => [0x68, 0xA8, 0x68, 0xAA, 0x68, 0x40][(addr - 0xEA81) as usize],
        // $FCE2: RTI (reset stub)
        0xFCE2 => 0x40,
        // $FE00: NOP (virtual sentinel PC for init/play return)
        0xFE00 => 0xEA,
        // $FE43: JMP ($0318) (NMI entry)
        0xFE43..=0xFE45 => [0x6C, 0x18, 0x03][(addr - 0xFE43) as usize],
        // $FE47: PHA; TXA; PHA; TYA; PHA; BIT $DD0D; JMP $FEBC
        0xFE47..=0xFE50 => [0x48, 0x8A, 0x48, 0x98, 0x48, 0x2C, 0x0D, 0xDD, 0x4C, 0xBC][(addr - 0xFE47) as usize],
        0xFE51 => 0xFE,
        // $FE66: RTI (BRK default)
        0xFE66 => 0x40,
        // $FEBC: PLA; TAY; PLA; TAX; PLA; RTI
        0xFEBC..=0xFEC1 => [0x68, 0xA8, 0x68, 0xAA, 0x68, 0x40][(addr - 0xFEBC) as usize],
        // $FF48: PHA; TXA; PHA; TYA; PHA; TSX; LDA $0104,X; AND #$10; BNE +3; JMP ($0314); JMP ($0316)
        0xFF48..=0xFF5A => [
            0x48, 0x8A, 0x48, 0x98, 0x48, 0xBA, 0xBD, 0x04, 0x01, 0x29, 0x10, 0xD0, 0x03, 0x6C,
            0x14, 0x03, 0x6C, 0x16, 0x03,
        ][(addr - 0xFF48) as usize],
        // Hardware vectors
        0xFFFA => 0x43,
        0xFFFB => 0xFE,
        0xFFFC => 0xE2,
        0xFFFD => 0xFC,
        0xFFFE => 0x48,
        0xFFFF => 0xFF,
        // Common KERNAL jump table entries -> RTS
        0xFF81..=0xFFF5 => 0x60,
        _ => 0x60,
    }
}

#[derive(Clone)]
pub struct C64Machine {
    pub cpu: Cpu6510,
    ram: Box<[u8; 65536]>,
    pub port_ddr: u8,
    pub port_data: u8,
    pub vic: Vic2,
    pub cia1: Cia,
    pub cia2: Cia,
    pub is_ntsc: bool,
    pub is_rsid: bool,
    pub play_addr: u16,
    pub use_cia_speed: bool,
    pub sid_addresses: [u16; 3],
    pub num_sids: usize,
    pub sid_shadow_regs: [[u8; 25]; 3],
    pub sid_d418_writes: u32,
    cpu_idle: bool,
    in_play_call: bool,
    play_call_cycles: u32,
    prev_nmi_line: bool,
    sid_write_count: u64,
    pub total_cycles: u64,
    pub frame_count: u32,
    cycle_debt: u32,
    calls_in_window: u32,
    window_cycles: u64,
    pub effective_hz: f32,
}

struct MachineBus<'a> {
    m: &'a mut C64Machine,
    sids: Option<&'a mut [StatefulSidChip]>,
    pending_sid_cycles: u32,
}

impl<'a> MachineBus<'a> {
    #[inline]
    fn io_enabled(&self) -> bool {
        (self.m.port_data & 0x03) != 0 && (self.m.port_data & 0x04) != 0
    }

    #[inline]
    fn match_sid_chip(&self, addr: u16) -> Option<(usize, u8)> {
        if self.m.num_sids == 1 {
            if (0xD400..=0xD7FF).contains(&addr) {
                return Some((0, (addr & 0x1F) as u8));
            }
            return None;
        }
        for c in 0..self.m.num_sids.min(3) {
            let base = self.m.sid_addresses[c];
            if addr >= base && addr <= base.saturating_add(0x1F) {
                return Some((c, (addr - base) as u8));
            }
        }
        None
    }

    #[inline]
    fn flush_sid_cycles(&mut self) {
        let dt = self.pending_sid_cycles;
        if dt > 0 {
            if let Some(sids) = self.sids.as_deref_mut() {
                for sid in sids.iter_mut() {
                    sid.clock_cycles_accumulate(dt);
                }
            }
            self.pending_sid_cycles = 0;
        }
    }
}

impl CpuBus for MachineBus<'_> {
    fn read(&mut self, addr: u16) -> u8 {
        match addr {
            0x0000 => self.m.port_ddr,
            0x0001 => self.m.port_data,
            0xD000..=0xDFFF if self.io_enabled() => {
                if let Some((chip_idx, reg)) = self.match_sid_chip(addr) {
                    self.flush_sid_cycles();
                    return self
                        .sids
                        .as_ref()
                        .and_then(|s| s.get(chip_idx))
                        .map_or(0, |s| s.read_reg(reg));
                }
                match addr {
                    0xD000..=0xD3FF => self.m.vic.read((addr & 0x3F) as u8),
                    0xD800..=0xDBFF => self.m.ram[addr as usize],
                    0xDC00..=0xDCFF => self.m.cia1.read((addr & 0x0F) as u8),
                    0xDD00..=0xDDFF => self.m.cia2.read((addr & 0x0F) as u8),
                    _ => 0xFF,
                }
            }
            0xE000..=0xFFFF if (self.m.port_data & 0x02) != 0 => read_kernal_rom(addr),
            _ => self.m.ram[addr as usize],
        }
    }

    fn write(&mut self, addr: u16, val: u8) {
        match addr {
            0x0000 => self.m.port_ddr = val,
            0x0001 => self.m.port_data = (val & 0x07) | (self.m.port_data & 0xF8),
            0xD000..=0xDFFF if self.io_enabled() => {
                if let Some((chip_idx, reg)) = self.match_sid_chip(addr) {
                    self.flush_sid_cycles();
                    self.m.sid_write_count = self.m.sid_write_count.wrapping_add(1);
                    if reg == 0x18 {
                        self.m.sid_d418_writes = self.m.sid_d418_writes.saturating_add(1);
                    }
                    if chip_idx < 3 && (reg as usize) < 25 {
                        self.m.sid_shadow_regs[chip_idx][reg as usize] = val;
                    }
                    if let Some(sids) = self.sids.as_deref_mut() {
                        if let Some(sid) = sids.get_mut(chip_idx) {
                            sid.write_reg(reg, val);
                        }
                    }
                    return;
                }
                match addr {
                    0xD000..=0xD3FF => self.m.vic.write((addr & 0x3F) as u8, val),
                    0xD800..=0xDBFF => self.m.ram[addr as usize] = val,
                    0xDC00..=0xDCFF => self.m.cia1.write((addr & 0x0F) as u8, val),
                    0xDD00..=0xDDFF => self.m.cia2.write((addr & 0x0F) as u8, val),
                    _ => {}
                }
            }
            _ => self.m.ram[addr as usize] = val,
        }
    }
}

impl Default for C64Machine {
    fn default() -> Self {
        Self::new()
    }
}

impl C64Machine {
    pub fn new() -> Self {
        Self {
            cpu: Cpu6510::new(),
            ram: Box::new([0u8; 65536]),
            port_ddr: 0x2F,
            port_data: 0x37,
            vic: Vic2::new(false),
            cia1: Cia::new(0x4CC7, false),
            cia2: Cia::new(0xFFFF, false),
            is_ntsc: false,
            is_rsid: false,
            play_addr: 0,
            use_cia_speed: false,
            sid_addresses: [0xD400, 0xD420, 0xD440],
            num_sids: 1,
            sid_shadow_regs: [[0u8; 25]; 3],
            sid_d418_writes: 0,
            cpu_idle: true,
            in_play_call: false,
            play_call_cycles: 0,
            prev_nmi_line: false,
            sid_write_count: 0,
            total_cycles: 0,
            frame_count: 0,
            cycle_debt: 0,
            calls_in_window: 0,
            window_cycles: 0,
            effective_hz: 50.0,
        }
    }

    pub fn set_ntsc(&mut self, is_ntsc: bool) {
        self.is_ntsc = is_ntsc;
        self.vic.is_ntsc = is_ntsc;
    }

    pub fn copy_from(&mut self, other: &C64Machine) {
        self.cpu = other.cpu.clone();
        self.ram.copy_from_slice(&*other.ram);
        self.port_ddr = other.port_ddr;
        self.port_data = other.port_data;
        self.vic = other.vic.clone();
        self.cia1 = other.cia1.clone();
        self.cia2 = other.cia2.clone();
        self.is_ntsc = other.is_ntsc;
        self.is_rsid = other.is_rsid;
        self.play_addr = other.play_addr;
        self.use_cia_speed = other.use_cia_speed;
        self.sid_addresses = other.sid_addresses;
        self.num_sids = other.num_sids;
        self.sid_shadow_regs = other.sid_shadow_regs;
        self.sid_d418_writes = other.sid_d418_writes;
        self.cpu_idle = other.cpu_idle;
        self.in_play_call = other.in_play_call;
        self.play_call_cycles = other.play_call_cycles;
        self.prev_nmi_line = other.prev_nmi_line;
        self.sid_write_count = other.sid_write_count;
        self.total_cycles = other.total_cycles;
        self.frame_count = other.frame_count;
        self.cycle_debt = other.cycle_debt;
        self.calls_in_window = other.calls_in_window;
        self.window_cycles = other.window_cycles;
        self.effective_hz = other.effective_hz;
    }

    #[inline]
    pub fn clock_hz(&self) -> f64 {
        if self.is_ntsc { NTSC_CLOCK_HZ } else { PAL_CLOCK_HZ }
    }

    #[inline]
    fn refresh_interrupt_lines(&mut self) {
        self.cpu.irq_pending = self.vic.irq_line || self.cia1.irq_line;
        let nmi_line = self.cia2.irq_line;
        if nmi_line && !self.prev_nmi_line {
            self.cpu.nmi_pending = true;
        }
        self.prev_nmi_line = nmi_line;
    }

    fn call_subroutine(&mut self, addr: u16, set_play_flag: bool) {
        self.cpu_idle = false;
        self.in_play_call = set_play_flag;
        self.play_call_cycles = 0;
        let ret = SENTINEL_PC.wrapping_sub(1);
        self.ram[0x0100 | self.cpu.sp as usize] = (ret >> 8) as u8;
        self.cpu.sp = self.cpu.sp.wrapping_sub(1);
        self.ram[0x0100 | self.cpu.sp as usize] = ret as u8;
        self.cpu.sp = self.cpu.sp.wrapping_sub(1);
        self.cpu.pc = addr;
    }

    pub fn init_subtune(
        &mut self,
        header: &ParsedSidHeader,
        subtune: usize,
        is_ntsc: bool,
        sids: &mut [StatefulSidChip],
    ) {
        self.ram.fill(0);
        // Default KERNAL vectors in RAM ($0314 IRQ, $0316 BRK, $0318 NMI)
        self.ram[0x0314] = 0x31; self.ram[0x0315] = 0xEA;
        self.ram[0x0316] = 0x66; self.ram[0x0317] = 0xFE;
        self.ram[0x0318] = 0x47; self.ram[0x0319] = 0xFE;
        // Hardware vectors in RAM too (in case KERNAL is banked out via $01=$35)
        self.ram[0xFFFA] = 0x43; self.ram[0xFFFB] = 0xFE;
        self.ram[0xFFFC] = 0xE2; self.ram[0xFFFD] = 0xFC;
        self.ram[0xFFFE] = 0x48; self.ram[0xFFFF] = 0xFF;

        let load = header.load_addr as usize;
        let copy_len = header.payload.len().min(65536 - load);
        self.ram[load..load + copy_len].copy_from_slice(&header.payload[..copy_len]);

        self.is_ntsc = is_ntsc;
        self.is_rsid = header.format == SidFormat::Rsid;
        self.play_addr = header.play_addr;
        self.use_cia_speed = header.subtune_uses_cia(subtune);
        self.sid_addresses = header.sid_addresses;
        self.num_sids = header.num_sids.clamp(1, 3);
        self.sid_shadow_regs = [[0u8; 25]; 3];
        self.sid_d418_writes = 0;

        self.port_ddr = 0x2F;
        self.port_data = if self.is_rsid {
            0x37
        } else if header.init_addr >= 0xE000 || header.play_addr >= 0xE000 {
            0x35
        } else if (0xA000..0xC000).contains(&header.init_addr) {
            0x36
        } else {
            0x37
        };

        self.vic = Vic2::new(is_ntsc);
        let default_latch = if self.use_cia_speed {
            if is_ntsc { 0x4295 } else { 0x4025 }
        } else if is_ntsc {
            0x4295
        } else {
            0x4CC7
        };
        self.cia1 = Cia::new(default_latch, self.play_addr == 0);
        self.cia2 = Cia::new(0xFFFF, false);
        self.prev_nmi_line = false;
        self.sid_write_count = 0;
        self.total_cycles = 0;
        self.frame_count = 0;
        self.cycle_debt = 0;
        self.calls_in_window = 0;
        self.window_cycles = 0;
        self.effective_hz = if self.use_cia_speed {
            60.0
        } else if is_ntsc {
            60.0
        } else {
            50.0
        };

        self.cpu = Cpu6510::new();
        self.cpu.a = subtune.min(255) as u8;
        self.cpu.x = 0;
        self.cpu.y = 0;
        self.cpu.sp = 0xFD;
        self.cpu.p = if self.is_rsid { FLAG_U } else { FLAG_U | FLAG_I };
        self.call_subroutine(header.init_addr, false);

        if self.is_rsid {
            // Clock VIC/CIA alongside RSID init so non-returning loops without CLI still receive IRQs.
            let mut init_cycles = 0u64;
            while !self.cpu_idle
                && init_cycles < 200_000
                && !self.cpu.jammed
                && self.sid_write_count == 0
            {
                self.step_cycles(1024, Some(sids));
                init_cycles += 1024;
            }
        } else {
            // Pre-run PSID init subroutine (handles Exomizer/PuCrunch decrunchers).
            let mut init_cycles = 0u64;
            while !self.cpu_idle && init_cycles < MAX_INIT_CYCLES && !self.cpu.jammed {
                let cyc = {
                    let mut cpu = std::mem::take(&mut self.cpu);
                    let c = {
                        let mut bus = MachineBus {
                            m: self,
                            sids: Some(sids),
                            pending_sid_cycles: 0,
                        };
                        let c = cpu.step(&mut bus);
                        bus.pending_sid_cycles = c;
                        bus.flush_sid_cycles();
                        c
                    };
                    self.cpu = cpu;
                    c
                };
                init_cycles += cyc as u64;
                if self.cpu.pc == SENTINEL_PC {
                    self.cpu_idle = true;
                    self.cpu.p &= !FLAG_I;
                    break;
                }
                if init_cycles > 50_000 && self.sid_write_count > 16 {
                    break;
                }
            }
        }
        if self.cpu_idle {
            self.cpu.p &= !FLAG_I;
        }
    }

    /// Advances the C64 machine by `cycles` clock cycles, interleaving SID register writes
    /// accurately with `sids` (or skipping filter clocking when `sids` is `None` for fast seek).
    pub fn step_cycles(&mut self, cycles: u32, mut sids: Option<&mut [StatefulSidChip]>) {
        // Carry over instruction-boundary overshoot from the previous audio sample so
        // CPU, VIC-II, CIA timers, and SID chips stay 100% phase-locked with zero drift.
        if self.cycle_debt >= cycles {
            self.cycle_debt -= cycles;
            return;
        }
        let mut rem = cycles - self.cycle_debt;
        self.cycle_debt = 0;
        while rem > 0 {
            self.refresh_interrupt_lines();

            let take_interrupt = !self.cpu.jammed
                && (self.cpu.nmi_pending || (self.cpu.irq_pending && (self.cpu.p & FLAG_I) == 0));

            let step_cyc = if self.cpu_idle && !take_interrupt {
                let c = rem.min(32);
                if let Some(sids_ref) = sids.as_deref_mut() {
                    for sid in sids_ref.iter_mut() {
                        sid.clock_cycles_accumulate(c);
                    }
                }
                c
            } else {
                if take_interrupt {
                    self.cpu_idle = false;
                }
                let mut cpu = std::mem::take(&mut self.cpu);
                let c = {
                    let mut bus = MachineBus {
                        m: self,
                        sids: sids.as_deref_mut(),
                        pending_sid_cycles: 0,
                    };
                    let c = cpu.step(&mut bus);
                    bus.pending_sid_cycles += c;
                    bus.flush_sid_cycles();
                    c
                };
                self.cpu = cpu;
                if self.cpu.pc == SENTINEL_PC {
                    self.cpu_idle = true;
                    self.in_play_call = false;
                    self.play_call_cycles = 0;
                }
                c
            };

            let adv = step_cyc.max(1);
            self.vic.clock(adv);
            let ta_uf = self.cia1.clock(adv);
            self.cia2.clock(adv);
            self.total_cycles += adv as u64;
            self.window_cycles += adv as u64;

            if self.vic.vbi_triggered {
                self.frame_count = self.frame_count.wrapping_add(1);
            }

            if self.in_play_call {
                self.play_call_cycles = self.play_call_cycles.saturating_add(adv);
                if self.play_call_cycles >= MAX_PLAY_CYCLES {
                    self.cpu_idle = true;
                    self.in_play_call = false;
                    self.play_call_cycles = 0;
                }
            }

            if self.play_addr != 0 && self.cpu_idle && !self.in_play_call {
                let trigger = if self.use_cia_speed {
                    ta_uf
                } else {
                    self.vic.vbi_triggered
                };
                if trigger {
                    if !self.is_rsid {
                        if self.play_addr >= 0xE000 {
                            self.port_data = (self.port_data & 0xF8) | 0x05;
                        } else if (0xA000..0xC000).contains(&self.play_addr) {
                            self.port_data = (self.port_data & 0xF8) | 0x06;
                        }
                    }
                    self.call_subroutine(self.play_addr, true);
                    self.calls_in_window += 1;
                }
            } else if self.play_addr == 0 && (self.vic.vbi_triggered || ta_uf) {
                self.calls_in_window += 1;
            }

            let half_sec = (self.clock_hz() * 0.5) as u64;
            if self.window_cycles >= half_sec {
                let hz = (self.calls_in_window as f64) * self.clock_hz() / (self.window_cycles as f64);
                self.effective_hz = hz as f32;
                self.calls_in_window = 0;
                self.window_cycles = 0;
            }

            if adv >= rem {
                self.cycle_debt = adv - rem;
                break;
            }
            rem -= adv;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sid_parser::{SidClock, SidModel};

    #[test]
    fn init_subtune_preserves_payload_overlapping_ram_vectors() {
        let header = ParsedSidHeader {
            format: SidFormat::Psid,
            version: 2,
            load_addr: 0x0314,
            init_addr: 0x0316,
            play_addr: 0,
            songs: 1,
            start_song: 1,
            speed_flags: 0,
            title: String::new(),
            author: String::new(),
            released: String::new(),
            flags: 0,
            clock: SidClock::Pal,
            sid_models: [SidModel::Mos6581; 3],
            sid_addresses: [0xD400, 0xD420, 0xD440],
            num_sids: 1,
            start_page: 0,
            page_length: 0,
            md5: String::new(),
            payload: vec![0xAA, 0xBB, 0x60],
        };
        let mut machine = C64Machine::new();
        let mut sids = [StatefulSidChip::new(true, 44_100, false)];
        machine.init_subtune(&header, 0, false, &mut sids);
        assert_eq!(machine.ram[0x0314], 0xAA);
        assert_eq!(machine.ram[0x0315], 0xBB);
        assert_eq!(machine.ram[0x0316], 0x60);
    }
}
