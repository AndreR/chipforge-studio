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
