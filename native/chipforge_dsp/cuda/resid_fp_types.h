#pragma once

#include <stddef.h>
#include <stdint.h>

// Note flags bitmask for per-note control
#define RESID_FLAG_VOICE_FILTERED 0x01u
#define RESID_FLAG_IS_6581        0x02u
#define RESID_FLAG_TRIM_TEST_F0   0x04u
#define RESID_FLAG_PEAK_NORM      0x08u

// Per-patch feature extraction flags (optional patch_flags array in resid_fp_extract_features_batch)
#define RESID_PATCH_FLAG_IS_REF         0x01u
#define RESID_PATCH_FLAG_PITCH_STATIC   0x02u
#define RESID_PATCH_FLAG_SKIP_TICK_FLUX 0x04u
#define RESID_PATCH_FLAG_FAST_F1        0x08u

// Exact PAL C64 timing constants matching resid_fp.rs & sid_model.rs
#define RESID_PAL_CLOCK_HZ 985248.4
#define RESID_PAL_FPS      (985248.0 / 19656.0)

#define RESID_GT2_VOICE_NONLINEARITY_6581 0.9613160610660189f
#define RESID_GT2_VOICE_NONLINEARITY_8580 1.0f

#define RESID_SIDCAPS_6581     470e-12f
#define RESID_FC_TO_OSC        512.0f
#define RESID_EXT_PASS_FREQ    15915.6f

#define RESID_FULL_SCALE       (2047.0f * 255.0f)
#define RESID_INV_FULL_SCALE   (1.0f / (2047.0f * 255.0f))

// Stage 2b Feature Extraction Bounds
#define RESID_FEAT_MAX_FRAMES      256
#define RESID_FEAT_MAX_WIN_LEN     2048
#define RESID_FEAT_MAX_BINS        1025
#define RESID_FEAT_MAX_M_MAIN      2048
#define RESID_FEAT_MAX_S_WIN       1536
#define RESID_FEAT_MAX_M_SHORT     2048
#define RESID_FEAT_MAX_V_WIN       3072
#define RESID_FEAT_MAX_EFRAMES     192
#define RESID_FEAT_MAX_SFRAMES     96
#define RESID_FEAT_MAX_ATT_SLICE   64
#define RESID_FEAT_SCRATCH_FLOATS  16384

// 177 KB per chip model (8580 & 6581), read-only via __ldg in device kernels.
// Layout is plain C POD for zero-friction Rust #[repr(C)] FFI in Stage 2.
struct ChipTablesGpu {
    float dac[12];
    float env_dac[256];
    float wftable[11 * 4096];
    float wave_zero;
    float voice_dc;
    float nonlinearity;
    int32_t is_6581;
};

struct WaveformConfigGpu {
    float bias;
    float pulsestrength;
    float topbit;
    float distance;
    float stmix;
};

struct Float2Gpu {
    float x;
    float y;
};

// Precomputed STFT/ERB/Harmonic/Bluestein masks per unique (sr, win_len, midi_pitch).
// Uploaded once and cached in VRAM by CudaResidEngine.
struct FeatureMasksGpu {
    uint32_t sr;
    int32_t hop;
    int32_t win_len;
    int32_t n_bins;
    int32_t m_main;
    int32_t s_win;
    int32_t s_hop;
    int32_t s_nbins;
    int32_t m_short;
    int32_t e_win;
    int32_t e_hop;
    int32_t v_win;
    int32_t v_fft_len;
    int32_t v_lo_b[5];
    int32_t v_hi_b[5];
    int32_t vib_valid;
    int32_t has_sub;
    int32_t has_inter;
    int32_t flat_b0;
    int32_t flat_b1;
    float f0;
    float dc_max_hz;
    int32_t harm_b0[16];
    int32_t harm_b1[16];
    float harm_weights[16];
    int32_t erb_b0[24];
    int32_t erb_b1[24];
    int32_t s_band_b0[9];
    int32_t s_band_b1[9];
    float erb_error_weights[24];
    float short_weights[9];
    float window[RESID_FEAT_MAX_WIN_LEN];
    float s_window[RESID_FEAT_MAX_S_WIN];
    float v_hann[RESID_FEAT_MAX_V_WIN];
    float freqs[RESID_FEAT_MAX_BINS];
    float chroma_w[RESID_FEAT_MAX_BINS];
    uint8_t sub_mask[RESID_FEAT_MAX_BINS];
    uint8_t interharm_mask[RESID_FEAT_MAX_BINS];
    uint8_t valid_f_mask[RESID_FEAT_MAX_BINS];
    uint8_t chroma_cls[RESID_FEAT_MAX_BINS];
    int8_t fine48_bin[RESID_FEAT_MAX_BINS];
    uint8_t _pad[3];
};

// Compact GPU -> Host feature summary per candidate note (~12.9 KB instead of 278 KB PCM).
struct GpuAudioFeatures {
    float rms[RESID_FEAT_MAX_FRAMES];
    float onset_rms_fine[RESID_FEAT_MAX_EFRAMES];
    float onset_spec_fine[RESID_FEAT_MAX_SFRAMES * 9];
    float onset_flux_seq[RESID_FEAT_MAX_SFRAMES];
    float att_erb_seq[RESID_FEAT_MAX_ATT_SLICE * 24];
    float att_harm[16];
    float early_harm[16];
    float sust_harm_early[16];
    float sust_harm_late[16];
    float sust_harm_flicker[16];
    float rel_harm[16];
    float att_erb[24];
    float sust_erb[24];
    float sust_erb_early[24];
    float sust_erb_late[24];
    float rel_erb[24];
    float erb_grid_16x24[16 * 24];
    float early_decay_curve[15];
    float chroma_vec[12];
    float sust_fine_spec[48];
    float raw_rms;
    float raw_peak;
    float env_peak;
    float onset_rise_ms;
    float onset_post_flux_rms;
    float onset_post_flux_peak;
    float sust_early_rms;
    float sust_late_rms;
    float rel_rms;
    float rel_late_rms;
    float spec_roughness;
    float amp_roughness;
    float am_mod_fast;
    float am_mod_slow;
    float fine_am_ring;
    float tick_spec_flux;
    float sust_vib_cents;
    float max_win_vib_cents;
    float late_vib_cents;
    float fast_vib_cents;
    float vib_rate_hz;
    float p95_pitch_dev_cents;
    float sub_rumble;
    float interharm_ratio;
    float interharm_peak;
    float early_flatness;
    float sust_flatness;
    float early_band_flatness;
    float sust_band_flatness;
    float early_crest;
    float sust_crest;
    float early_acf;
    float sust_acf;
    float att_centroid;
    float early_centroid;
    float sust_centroid;
    float centroid_drop;
    float max_interior_spike;
    float max_interior_step;
    float mean_interior_step;
    float max_interior_spec_jump;
    float max_interior_hf_erb_burst;
    float max_interior_full_erb_burst;
    float max_interior_up_erb_jump;
    float max_interior_hf_burst;
    float max_interior_sample_click;
    float max_interior_dc_thump;
    float max_interior_erb_notch;
    float tonal_pitch_st;
    float tonal_strength;
    float early_pitch_dev_st;
    int32_t rise_frame;
    int32_t n_sframes;
    int32_t att_slice_len;
    int32_t early_decay_len;
    int32_t gate_frames;
    int32_t n_frames;
    int32_t n_eframes;
    float max_interior_rms_dropout;
    float max_dc_offset;
    float fine_am_rms_lo;
    float fine_am_rms_mid;
    float fine_am_rms_hi;
    float fine_am_pk_lo;
    float fine_am_pk_mid;
    float fine_am_pk_hi;
};

// Per-note RingMod/HardSync frequency-ratio sweep parameters (12 bytes POD).
struct ModParamsGpu {
    float   ring_mod_ratio;
    float   mod_ratio_end;
    uint8_t mod_sweep_ticks;
    uint8_t _pad[3];
};

#ifdef __cplusplus
static_assert(sizeof(ModParamsGpu) == 12, "ModParamsGpu size mismatch");
static_assert(alignof(ModParamsGpu) == 4, "ModParamsGpu align mismatch");
static_assert(offsetof(ModParamsGpu, ring_mod_ratio) == 0, "ModParamsGpu.ring_mod_ratio offset");
static_assert(offsetof(ModParamsGpu, mod_ratio_end) == 4, "ModParamsGpu.mod_ratio_end offset");
static_assert(offsetof(ModParamsGpu, mod_sweep_ticks) == 8, "ModParamsGpu.mod_sweep_ticks offset");
#endif

// Per-note scalar loss evaluation descriptor for resid_fp_eval_loss_batch (24 bytes POD)
struct PatchLossJobGpu {
    uint32_t feat_idx;          // index into d_cand_feats
    uint32_t ref_idx;           // index into d_ref_feats
    float    vel_dyn;
    float    brightness;
    float    static_pitch_loss; // precomputed 0.08 * pitch_loss + wt_held_pitch_loss (genome-only)
    uint8_t  genome_ad;
    uint8_t  genome_gatetimer;
    uint8_t  multispeed;
    uint8_t  flags;             // bit 0 = include eval_fine_am_ring_penalty, bit 1 = fast_f1_loss
};

// Multi-voice shared-filter job specification for resid_fp_shared_filter_batch (32 bytes POD)
struct SharedFilterJobSpecGpu {
    int32_t  idx1;
    int32_t  idx2;
    int32_t  idx3;              // < 0 => 2-voice mode (v3 = 0)
    uint32_t flags;             // bit 0: has_filter, bit 1: is_6581, bit 2: trim_test_f0, bit 3: peak_norm, bits 4..6: vmask (0..7)
    float    gain1;             // normalized (gain1 + gain2 + gain3 == 1.0f)
    float    gain2;
    float    gain3;
    int32_t  n_frames;          // <= max_frames
};

// ============================================================================
// Phase 3B / 5B Next-Gen Kernels: Linear-STFT Mix, Analytic 8580 Filter, Drum Loss
// ============================================================================

// 56 bytes POD
struct MixStftSpecGpu {
    uint32_t lib_idx;
    uint32_t fixed_idx;
    uint32_t ref_idx;
    uint32_t mask_idx;
    float    layer_gain;
    float    inv_gain;
    float    fixed_peak;
    float    layer_peak;
    float    vel_dyn;
    float    brightness;
    float    static_pitch_loss;
    float    gate_sec;          // < 0.0f => None
    float    pre_norm_raw_peak; // max(fixed_weighted_raw_peak * inv_gain, (lib_raw_peak > 1 ? lib_raw_peak * layer_gain * inv_gain : 0))
    uint8_t  genome_ad;
    uint8_t  genome_gatetimer;
    uint8_t  multispeed;
    uint8_t  flags;             // bit 0 = fast_f1_loss
};

// 44 bytes POD
struct AnalyticFilterJobGpu {
    uint32_t dry_idx;
    uint32_t filt_idx;
    uint32_t ref_idx;
    uint32_t mask_idx;
    float    vel_dyn;
    float    brightness;
    float    static_pitch_loss;
    float    gate_sec;          // < 0.0f => None
    float    env_peak;
    uint8_t  genome_ad;
    uint8_t  genome_gatetimer;
    uint8_t  multispeed;
    uint8_t  flags;             // bit 0 = fast_f1_loss, bit 1 = apply_extfilt, bit 2 = peak_norm
    int32_t  n_filt_frames;     // <= filt_frame_stride
};

#define RESID_DRUM_MAX_CHAT_FRAMES 128
#define RESID_DRUM_MAX_HF5_FRAMES 320

struct DrumFftConfigGpu {
    int32_t i0;
    int32_t copy_len;
    int32_t fft_len;
    int32_t n_bins;
    int32_t b_30_0;
    int32_t b_30_1;
    int32_t b_mh_0;
    int32_t b_mh_1;
    int32_t b_lo_0;
    int32_t b_lo_1;
    int32_t b_mid_0;
    int32_t b_mid_1;
    int32_t b_hi_0;
    int32_t b_hi_1;
    int32_t b_chat_hf_0;
    int32_t b_chat_hf_1;
    int32_t b_chat_flat_0;
    int32_t b_chat_flat_1;
    float   df;
    int32_t erb_b0[24];
    int32_t erb_b1[24];
    int32_t chat_b0[8];
    int32_t chat_b1[8];
    uint8_t log48_mode[48]; // 0 = empty, 1 = range [a..=b] * f, 2 = interp (a, b, frac=f)
    int32_t log48_a[48];
    int32_t log48_b[48];
    float   log48_f[48];
};

// Precomputed per-(sr, n_samples) drum bin/window layout:
// cfg[0]=trans(0..42ms), cfg[1]=body(35..165ms), cfg[2]=tail(155..380ms),
// cfg[3]=band_ratios(0..165ms), cfg[4]=chatter(10ms), cfg[5]=trajectories(8 frames),
// cfg[6]=fine_4096, cfg[7]=hf5_chatter(5ms >=400Hz)
struct DrumMasksGpu {
    uint32_t sr;
    int32_t  n_samples;
    int32_t  hop10;
    int32_t  chat_n_frames;
    int32_t  hop5;
    int32_t  hf5_n_frames;
    int32_t  hop20;
    int32_t  hop_far;
    int32_t  start_far;
    int32_t  has_far_tail;
    int32_t  fine_max_n;
    int32_t  fine_step;
    int32_t  traj_max_n;
    int32_t  traj_fft_len;
    DrumFftConfigGpu cfg[8];
};

struct DrumRefFeaturesGpu {
    float peak;
    float erb_trans[24];
    float erb_body[24];
    float erb_tail[24];
    float fine_spec_db[48];
    float env_curve[20];
    float far_tail_curve[6];
    int32_t has_far_tail;
    float centroid_trans;
    float centroid_body;
    float flatness_trans;
    float flatness_body;
    float crest_trans;
    float crest_body;
    float band_ratios[3];
    float decay_ratio;
    float am_chatter;
    float hf_band_chatter;
    float fine_mod_ring;
    float f0_curve[8];
    float centroid_curve[8];
    uint32_t sr;
    int32_t  n_samples;
    float    hf5_chatter;
    float    short_flat_p20;
    float    _pad_hf5[3];
};

// 16 bytes POD
struct DrumLossJobGpu {
    uint32_t wav_idx;
    uint32_t ref_idx;
    float    tonal_noise_pen;
    uint32_t _pad;
};
