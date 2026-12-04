#pragma once

#include <stdint.h>

// Note flags bitmask for per-note control
#define RESID_FLAG_VOICE_FILTERED 0x01u
#define RESID_FLAG_IS_6581        0x02u
#define RESID_FLAG_TRIM_TEST_F0   0x04u
#define RESID_FLAG_PEAK_NORM      0x08u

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
#define RESID_FEAT_MAX_M_MAIN      4096
#define RESID_FEAT_MAX_S_WIN       1536
#define RESID_FEAT_MAX_M_SHORT     4096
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
    Float2Gpu main_chirp_w[RESID_FEAT_MAX_WIN_LEN];
    Float2Gpu main_chirp_b_fft[RESID_FEAT_MAX_M_MAIN];
    Float2Gpu short_chirp_w[RESID_FEAT_MAX_S_WIN];
    Float2Gpu short_chirp_b_fft[RESID_FEAT_MAX_M_SHORT];
    float freqs[RESID_FEAT_MAX_BINS];
    uint8_t sub_mask[RESID_FEAT_MAX_BINS];
    uint8_t interharm_mask[RESID_FEAT_MAX_BINS];
    uint8_t valid_f_mask[RESID_FEAT_MAX_BINS];
    uint8_t _pad[1];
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
    float early_decay_curve[15];
    float chroma_vec[12];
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
    float tick_spec_flux;
    float sust_vib_cents;
    float max_win_vib_cents;
    float late_vib_cents;
    float fast_vib_cents;
    float vib_rate_hz;
    float p95_pitch_dev_cents;
    float sub_rumble;
    float interharm_ratio;
    float early_flatness;
    float sust_flatness;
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
    int32_t _pad[1];
};
