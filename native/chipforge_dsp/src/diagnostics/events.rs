/// Orthogonal defect factor codes shared byte-for-byte with C# `DiagFactorCode` (`22` = `UserReportedDefect` is managed-only).
#[repr(u16)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum FactorCode {
    Unknown = 0,
    PitchDetune = 1,
    VibratoDrift = 2,
    RoughModulation = 3,
    DissonantClashIntra = 4,
    DissonantClashInter = 5,
    HarshSharpness = 6,
    ResonanceSpike = 7,
    IntrusiveDominance = 8,
    ClickGlitch = 9,
    SustainChop = 10,
    Filter6581Collapse = 11,
    Filter6581Imd = 12,
    Filter6581CornerRisk = 13,
    AdsrMissedAttack = 14,
    OctaveOrArpError = 15,
    EnvelopeMismatch = 16,
    TimbreClash = 17,
    MaskedInMix = 18,
    OverpoweringInMix = 19,
    SalienceNoteDrop = 20,
    StereoPhaseCancel = 21,
    FilterLeakOrJump = 23,
    IllegalModulation = 24,
    HardCutRelease = 25,
}

impl FactorCode {
    pub fn from_u16(v: u16) -> Self {
        match v {
            1 => Self::PitchDetune,
            2 => Self::VibratoDrift,
            3 => Self::RoughModulation,
            4 => Self::DissonantClashIntra,
            5 => Self::DissonantClashInter,
            6 => Self::HarshSharpness,
            7 => Self::ResonanceSpike,
            8 => Self::IntrusiveDominance,
            9 => Self::ClickGlitch,
            10 => Self::SustainChop,
            11 => Self::Filter6581Collapse,
            12 => Self::Filter6581Imd,
            13 => Self::Filter6581CornerRisk,
            14 => Self::AdsrMissedAttack,
            15 => Self::OctaveOrArpError,
            16 => Self::EnvelopeMismatch,
            17 => Self::TimbreClash,
            18 => Self::MaskedInMix,
            19 => Self::OverpoweringInMix,
            20 => Self::SalienceNoteDrop,
            21 => Self::StereoPhaseCancel,
            23 => Self::FilterLeakOrJump,
            24 => Self::IllegalModulation,
            25 => Self::HardCutRelease,
            _ => Self::Unknown,
        }
    }
}

/// Severity tiers shared byte-for-byte with C# `DiagSeverity`.
#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum Severity {
    Low = 1,
    Med = 2,
    High = 3,
}

/// Deterministic causal fault domains shared byte-for-byte with C# `DiagFaultDomain`.
#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum FaultDomain {
    UnknownExternalWav = 0,
    SidFontPatchDesign = 1,
    AccompanimentVoiceLeading = 2,
    EngineTimingOrFilter = 3,
    VoiceAllocatorPriority = 4,
    HardwarePolyphonyCeiling = 5,
}

pub const VITALITY_FLAG_BRIGHTNESS_COLLAPSED: u32 = 1 << 0;
pub const VITALITY_FLAG_DUTY_THINNED: u32 = 1 << 1;
pub const VITALITY_FLAG_TRANSIENT_CREST_LOST: u32 = 1 << 2;
pub const VITALITY_FLAG_TRANSIENT_CREST_CHOPPED: u32 = 1 << 3;

/// Blittable hygiene summary for standalone WAV analysis (`56` bytes, align `8`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeWavHygieneReport {
    pub sample_rate: u32,
    pub clipped_samples: u32,
    pub total_frames: u64,
    pub first_active_frame: u64,
    pub last_active_frame: u64,
    pub integrated_lufs: f32,
    pub true_peak_dbtp: f32,
    pub raw_peak: f32,
    pub dc_offset: f32,
    pub sub_rumble_db: f32,
    pub _pad0: u32,
}

/// Blittable A/B comparison & anti-reward-hacking vitality metrics (`64` bytes, align `8`).
#[repr(C, align(8))]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeAbMetrics {
    pub brightness_retention: f32,
    pub sid_high_erb_share: f32,
    pub voiced_duty_cycle: f32,
    pub sid_active_voice_sec: f32,
    pub transient_crest_ratio: f32,
    pub sid_transient_crest: f32,
    pub windowed_chroma_cosine_mean: f32,
    pub salience_note_recall: f32,
    pub macro_dynamics_corr: f32,
    pub ceiling_constrained_frames: u32,
    pub total_evaluated_frames: u32,
    pub vitality_flags: u32,
    pub ref_high_erb_share: f32,
    pub ref_active_voice_sec: f32,
    pub ref_transient_crest: f32,
    pub _pad0: u32,
}

/// Flat blittable defect event span (`80` bytes, align `8`).
/// Contains zero pointers and zero strings; managed code hydrates names, Bar.Beat, and `∇_text`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeDefectSpan {
    pub factor_code: u16,
    pub severity: u8,
    pub fault_domain: u8,
    pub target_voice: i8,
    pub antagonist_voice: i8,
    pub chip_idx: i8,
    pub _pad0: u8,
    pub start_frame: u64,
    pub end_frame: u64,
    pub peak_frame: u64,
    pub start_row: i32,
    pub end_row: i32,
    pub peak_row: i32,
    pub peak_value: f32,
    pub mean_value: f32,
    pub threshold_value: f32,
    pub freq_lo_hz: f32,
    pub freq_hi_hz: f32,
    pub target_regs: [u8; 7],
    pub chip_filter_regs: [u8; 4],
    pub _pad1: u8,
    pub _pad2: u32,
}

/// Raw frame-level candidate prior to hysteresis merging.
#[derive(Clone, Copy, Debug)]
pub struct RawDefectHit {
    pub factor_code: FactorCode,
    pub severity: Severity,
    pub fault_domain: FaultDomain,
    pub target_voice: i8,
    pub antagonist_voice: i8,
    pub chip_idx: i8,
    pub start_frame: u64,
    pub end_frame: u64,
    pub row_idx: i32,
    pub value: f32,
    pub threshold: f32,
    pub freq_lo_hz: f32,
    pub freq_hi_hz: f32,
    pub target_regs: [u8; 7],
    pub chip_filter_regs: [u8; 4],
}

/// Merges consecutive defect hits of identical `(factor_code, target_voice, antagonist_voice)`
/// across gaps up to `max_gap_ms`, retaining only spans meeting `min_duration_ms`.
pub fn merge_defect_events(
    mut hits: Vec<RawDefectHit>,
    sample_rate: u32,
    max_gap_ms: f64,
    min_dur_for: impl Fn(FactorCode) -> f64,
) -> Vec<NativeDefectSpan> {
    if hits.is_empty() {
        return Vec::new();
    }
    let sr = sample_rate.max(8000) as f64;
    let max_gap_frames = ((max_gap_ms * sr) / 1000.0).round() as u64;

    hits.sort_by_key(|h| {
        (
            h.factor_code as u16,
            h.target_voice,
            h.antagonist_voice,
            h.chip_idx,
            h.start_frame,
        )
    });

    struct Acc {
        span: NativeDefectSpan,
        sum_val: f64,
        count: usize,
        peak_abs: f32,
    }

    let mut out = Vec::new();
    let mut cur: Option<Acc> = None;

    let flush = |acc: Acc, out: &mut Vec<NativeDefectSpan>| {
        let dur_ms = ((acc.span.end_frame.saturating_sub(acc.span.start_frame)) as f64 * 1000.0) / sr;
        let min_ms = min_dur_for(FactorCode::from_u16(acc.span.factor_code));
        if dur_ms >= min_ms {
            let mut s = acc.span;
            s.mean_value = if acc.count > 0 {
                (acc.sum_val / (acc.count as f64)) as f32
            } else {
                s.peak_value
            };
            out.push(s);
        }
    };

    for h in hits {
        let val_abs = h.value.abs();
        let can_merge = if let Some(ref a) = cur {
            a.span.factor_code == h.factor_code as u16
                && a.span.target_voice == h.target_voice
                && a.span.antagonist_voice == h.antagonist_voice
                && a.span.chip_idx == h.chip_idx
                && h.start_frame <= a.span.end_frame.saturating_add(max_gap_frames)
        } else {
            false
        };

        if can_merge {
            if let Some(ref mut a) = cur {
                a.span.end_frame = a.span.end_frame.max(h.end_frame);
                if h.row_idx >= 0 {
                    if a.span.start_row < 0 {
                        a.span.start_row = h.row_idx;
                    }
                    a.span.end_row = a.span.end_row.max(h.row_idx);
                }
                if (h.severity as u8) > a.span.severity {
                    a.span.severity = h.severity as u8;
                }
                if val_abs > a.peak_abs {
                    a.peak_abs = val_abs;
                    a.span.peak_value = h.value;
                    a.span.threshold_value = h.threshold;
                    a.span.peak_frame = h.start_frame + (h.end_frame.saturating_sub(h.start_frame)) / 2;
                    a.span.peak_row = h.row_idx;
                    a.span.target_regs = h.target_regs;
                    a.span.chip_filter_regs = h.chip_filter_regs;
                }
                if h.freq_lo_hz > 0.0 && (a.span.freq_lo_hz <= 0.0 || h.freq_lo_hz < a.span.freq_lo_hz) {
                    a.span.freq_lo_hz = h.freq_lo_hz;
                }
                a.span.freq_hi_hz = a.span.freq_hi_hz.max(h.freq_hi_hz);
                a.sum_val += h.value as f64;
                a.count += 1;
            }
        } else {
            if let Some(prev) = cur.take() {
                flush(prev, &mut out);
            }
            cur = Some(Acc {
                span: NativeDefectSpan {
                    factor_code: h.factor_code as u16,
                    severity: h.severity as u8,
                    fault_domain: h.fault_domain as u8,
                    target_voice: h.target_voice,
                    antagonist_voice: h.antagonist_voice,
                    chip_idx: h.chip_idx,
                    _pad0: 0,
                    start_frame: h.start_frame,
                    end_frame: h.end_frame,
                    peak_frame: h.start_frame + (h.end_frame.saturating_sub(h.start_frame)) / 2,
                    start_row: h.row_idx,
                    end_row: h.row_idx,
                    peak_row: h.row_idx,
                    peak_value: h.value,
                    mean_value: h.value,
                    threshold_value: h.threshold,
                    freq_lo_hz: h.freq_lo_hz,
                    freq_hi_hz: h.freq_hi_hz,
                    target_regs: h.target_regs,
                    chip_filter_regs: h.chip_filter_regs,
                    _pad1: 0,
                    _pad2: 0,
                },
                sum_val: h.value as f64,
                count: 1,
                peak_abs: val_abs,
            });
        }
    }
    if let Some(prev) = cur {
        flush(prev, &mut out);
    }

    out.sort_by_key(|s| (std::cmp::Reverse(s.severity), s.start_frame, s.factor_code));
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn event_ffi_struct_layouts_match_spec() {
        assert_eq!(std::mem::size_of::<NativeWavHygieneReport>(), 56);
        assert_eq!(std::mem::align_of::<NativeWavHygieneReport>(), 8);
        assert_eq!(std::mem::size_of::<NativeAbMetrics>(), 64);
        assert_eq!(std::mem::align_of::<NativeAbMetrics>(), 8);
        assert_eq!(std::mem::size_of::<NativeDefectSpan>(), 80);
        assert_eq!(std::mem::align_of::<NativeDefectSpan>(), 8);
    }

    #[test]
    fn merge_defect_events_updates_threshold_with_peak_hit() {
        let base = RawDefectHit {
            factor_code: FactorCode::FilterLeakOrJump,
            severity: Severity::Med,
            fault_domain: FaultDomain::EngineTimingOrFilter,
            target_voice: 0,
            antagonist_voice: -1,
            chip_idx: 0,
            start_frame: 0,
            end_frame: 480,
            row_idx: 1,
            value: 0.50,
            threshold: 0.35,
            freq_lo_hz: 200.0,
            freq_hi_hz: 300.0,
            target_regs: [0; 7],
            chip_filter_regs: [0; 4],
        };
        let mode_flip = RawDefectHit {
            severity: Severity::High,
            start_frame: 480,
            end_frame: 960,
            row_idx: 2,
            value: 1.0,
            threshold: 0.0,
            ..base
        };
        let merged = merge_defect_events(vec![base, mode_flip], 48_000, 60.0, |_| 0.0);
        assert_eq!(merged.len(), 1);
        assert!((merged[0].peak_value - 1.0).abs() < 1e-6);
        assert!((merged[0].threshold_value - 0.0).abs() < 1e-6);

        let bigger_cut = RawDefectHit {
            start_frame: 960,
            end_frame: 1440,
            row_idx: 3,
            value: 1.60,
            threshold: 0.35,
            ..mode_flip
        };
        let merged2 = merge_defect_events(vec![mode_flip, bigger_cut], 48_000, 60.0, |_| 0.0);
        assert_eq!(merged2.len(), 1);
        assert!((merged2[0].peak_value - 1.60).abs() < 1e-6);
        assert!((merged2[0].threshold_value - 0.35).abs() < 1e-6);
    }
}
