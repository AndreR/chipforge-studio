#include "resid_fp_types.h"
#include <math.h>
#include <stdint.h>

// ============================================================================
// Constant Tables (Hardware SID ADSR & Constants)
// ============================================================================

__constant__ int32_t c_rate_counter_period[16] = {
    9, 32, 63, 95, 149, 220, 267, 313,
    392, 977, 1954, 3126, 3907, 11720, 19532, 31251
};

__constant__ uint8_t c_sustain_level[16] = {
    0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
    0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF
};

// Precomputed reciprocals 1.0f / k (k = 0..31) in constant memory so ptxas never
// rematerializes full IEEE-754 --prec-div=true divisions inside hot sample loops.
__constant__ float c_inv_u32[32] = {
    0.0f,
    1.0f / 1.0f,  1.0f / 2.0f,  1.0f / 3.0f,  1.0f / 4.0f,
    1.0f / 5.0f,  1.0f / 6.0f,  1.0f / 7.0f,  1.0f / 8.0f,
    1.0f / 9.0f,  1.0f / 10.0f, 1.0f / 11.0f, 1.0f / 12.0f,
    1.0f / 13.0f, 1.0f / 14.0f, 1.0f / 15.0f, 1.0f / 16.0f,
    1.0f / 17.0f, 1.0f / 18.0f, 1.0f / 19.0f, 1.0f / 20.0f,
    1.0f / 21.0f, 1.0f / 22.0f, 1.0f / 23.0f, 1.0f / 24.0f,
    1.0f / 25.0f, 1.0f / 26.0f, 1.0f / 27.0f, 1.0f / 28.0f,
    1.0f / 29.0f, 1.0f / 30.0f, 1.0f / 31.0f
};

// ============================================================================
// Device Helpers
// ============================================================================

__device__ __forceinline__ float kinked_dac_dev(uint32_t x, float nonlinearity, int max_bits) {
    float value = 0.0f;
    uint32_t bit = 1u;
    float weight = 1.0f;
    const float dir = 2.0f * nonlinearity;
    for (int i = 0; i < max_bits; ++i) {
        if ((x & bit) != 0u) {
            value += weight;
        }
        bit <<= 1;
        weight *= dir;
    }
    return value / (weight / nonlinearity / nonlinearity) * (float)(1u << max_bits);
}

__device__ __forceinline__ float fastexp_dev(float val) {
    float v = fminf(fmaxf(val, -80.0f), 80.0f);
    const float A = 8388608.0f / 0.6931471805599453f;
    const float B_MINUS_C = 8388608.0f * 127.0f - 60801.48f * 8.0f + 0.5f;
    int32_t i = (int32_t)(A * v + B_MINUS_C);
    return __int_as_float((uint32_t)i);
}

// ============================================================================
// EnvelopeGeneratorDev (exact port of EnvelopeGeneratorFp in resid_fp.rs)
// ============================================================================

enum EnvStateDev : uint8_t {
    ENV_ATTACK = 0,
    ENV_DECAY_SUSTAIN = 1,
    ENV_RELEASE = 2
};

struct EnvelopeGeneratorDev {
    int32_t rate_counter;
    int32_t rate_period;
    float envelope_counter_dac;
    uint8_t exponential_counter;
    uint8_t exponential_counter_period;
    uint8_t envelope_counter;
    uint8_t hold_zero;
    uint8_t attack;
    uint8_t decay;
    uint8_t sustain;
    uint8_t release;
    uint8_t gate;
    uint8_t state;

    __device__ __forceinline__ void reset() {
        rate_counter = 0;
        rate_period = 9;
        exponential_counter = 0;
        exponential_counter_period = 1;
        envelope_counter = 0;
        envelope_counter_dac = 0.0f;
        hold_zero = 1;
        attack = 0;
        decay = 0;
        sustain = 0;
        release = 0;
        gate = 0;
        state = ENV_RELEASE;
    }

    __device__ __forceinline__ void update_rate_period(int32_t new_period) {
        rate_period = new_period;
        if (rate_period - rate_counter > 0x7FFF) {
            rate_counter += 0x7FFF;
        }
        if (rate_period <= rate_counter) {
            rate_counter -= 0x7FFF;
        }
    }

    __device__ __forceinline__ void write_control_reg(uint8_t control) {
        uint8_t gate_next = control & 0x01u;
        if (gate == 0u && gate_next != 0u) {
            state = ENV_ATTACK;
            update_rate_period(c_rate_counter_period[attack]);
            hold_zero = 0;
        } else if (gate != 0u && gate_next == 0u) {
            state = ENV_RELEASE;
            update_rate_period(c_rate_counter_period[release]);
        }
        gate = gate_next;
    }

    __device__ __forceinline__ void write_attack_decay(uint8_t ad) {
        attack = (ad >> 4) & 0x0Fu;
        decay = ad & 0x0Fu;
        if (state == ENV_ATTACK) {
            update_rate_period(c_rate_counter_period[attack]);
        } else if (state == ENV_DECAY_SUSTAIN) {
            update_rate_period(c_rate_counter_period[decay]);
        }
    }

    __device__ __forceinline__ void write_sustain_release(uint8_t sr) {
        sustain = (sr >> 4) & 0x0Fu;
        release = sr & 0x0Fu;
        if (state == ENV_RELEASE) {
            update_rate_period(c_rate_counter_period[release]);
        }
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ void step_envelope(const ChipTablesGpu* __restrict__ tables) {
        rate_counter = 0;
        bool advance;
        if (state == ENV_ATTACK) {
            advance = true;
        } else {
            exponential_counter = (uint8_t)(exponential_counter + 1u);
            advance = (exponential_counter == exponential_counter_period);
        }

        if (advance) {
            exponential_counter = 0;
            if (hold_zero) {
                return;
            }
            if (state == ENV_ATTACK) {
                envelope_counter = (uint8_t)(envelope_counter + 1u);
                if (envelope_counter == 0xFFu) {
                    state = ENV_DECAY_SUSTAIN;
                    update_rate_period(c_rate_counter_period[decay]);
                }
            } else if (state == ENV_DECAY_SUSTAIN) {
                if (envelope_counter != c_sustain_level[sustain]) {
                    envelope_counter = (uint8_t)(envelope_counter - 1u);
                }
            } else {
                envelope_counter = (uint8_t)(envelope_counter - 1u);
            }

            switch (envelope_counter) {
                case 0xFF: exponential_counter_period = 1; break;
                case 0x5D: exponential_counter_period = 2; break;
                case 0x36: exponential_counter_period = 4; break;
                case 0x1A: exponential_counter_period = 8; break;
                case 0x0E: exponential_counter_period = 16; break;
                case 0x06: exponential_counter_period = 30; break;
                case 0x00:
                    exponential_counter_period = 1;
                    hold_zero = 1;
                    break;
                default: break;
            }
            if (CHIP_MODE == 1) {
                envelope_counter_dac = (float)envelope_counter;
            } else {
                envelope_counter_dac = __ldg(&tables->env_dac[envelope_counter]);
            }
        }
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ void clock(const ChipTablesGpu* __restrict__ tables) {
        rate_counter += 1;
        if (rate_counter != rate_period) {
            return;
        }
        step_envelope<CHIP_MODE>(tables);
    }
};

// ============================================================================
// WaveformGeneratorDev (exact port of WaveformGeneratorFp in resid_fp.rs)
// ============================================================================

struct WaveformGeneratorDev {
    uint32_t accumulator;
    uint32_t shift_register;
    float previous_dac;
    int32_t noise_overwrite_delay;
    uint16_t freq;
    uint16_t pw;
    uint8_t waveform;
    uint8_t test;
    uint8_t ring_mod;
    uint8_t sync;

    __device__ __forceinline__ void reset() {
        accumulator = 0;
        previous_dac = 0.0f;
        shift_register = 0x7FFFFCu;
        noise_overwrite_delay = 0;
        freq = 0;
        pw = 0;
        waveform = 0;
        test = 0;
        ring_mod = 0;
        sync = 0;
    }

    __device__ __forceinline__ uint32_t output_n() const {
        const uint32_t sr = shift_register;
        return ((sr & 0x400000u) >> 11)
             | ((sr & 0x100000u) >> 10)
             | ((sr & 0x010000u) >> 7)
             | ((sr & 0x002000u) >> 5)
             | ((sr & 0x000800u) >> 4)
             | ((sr & 0x000080u) >> 1)
             | ((sr & 0x000010u) << 1)
             | ((sr & 0x000004u) << 2);
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ float output(
        uint32_t sync_source_acc,
        const ChipTablesGpu* __restrict__ tables
    ) const {
        if (waveform == 0u || waveform > 7u) {
            return previous_dac;
        }
        uint32_t phase = accumulator >> 12;
        const bool pulse_hi = (test != 0u || phase >= (uint32_t)pw);
        if ((waveform & 3u) == 1u && ring_mod != 0u && (sync_source_acc & 0x800000u) != 0u) {
            phase ^= 0x800u;
        }
        if (CHIP_MODE == 1) {
            if (waveform == 4u) {
                return pulse_hi ? 2047.0f : -2048.0f;
            }
            if (waveform == 2u) {
                return (float)phase - 2048.0f;
            }
            if (waveform == 1u) {
                const uint32_t tri = ((phase & 0x800u) ? ((~phase) & 0x7FFu) : (phase & 0x7FFu)) << 1;
                return (float)tri - 2048.0f;
            }
            if (waveform >= 5u && !pulse_hi) {
                return -2048.0f;
            }
        }
        uint32_t idx = (waveform >= 4u && pulse_hi)
            ? (uint32_t)(waveform + 3u)
            : (uint32_t)(waveform - 1u);
        return __ldg(&tables->wftable[idx * 4096u + phase]);
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ void clock_noise(
        bool do_clock,
        const ChipTablesGpu* __restrict__ tables
    ) {
        if (do_clock) {
            uint32_t bit0 = ((shift_register >> 22) ^ (shift_register >> 17)) & 1u;
            shift_register = ((shift_register << 1) | bit0) & 0x7FFFFFu;
        }
        if (waveform > 8u) {
            shift_register &= 0x7FFFFFu
                ^ (1u << 22) ^ (1u << 20) ^ (1u << 16) ^ (1u << 13)
                ^ (1u << 11) ^ (1u << 7) ^ (1u << 4) ^ (1u << 2);
        }
        if (waveform >= 8u) {
            if (CHIP_MODE == 1) {
                previous_dac = (float)(output_n() & 0xFF0u) - 2048.0f;
            } else {
                uint8_t prev = (uint8_t)(output_n() >> 4);
                float out = __ldg(&tables->wave_zero);
                for (int i = 0; i < 8; ++i) {
                    if ((prev & (1u << i)) != 0u) {
                        out += __ldg(&tables->dac[i + 4]);
                    }
                }
                previous_dac = out;
            }
        }
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ void write_control_reg(
        uint32_t sync_source_acc,
        uint8_t control,
        const ChipTablesGpu* __restrict__ tables
    ) {
        uint8_t waveform_next = (control >> 4) & 0x0Fu;
        if (waveform_next == 0u && waveform >= 1u && waveform <= 7u) {
            previous_dac = output<CHIP_MODE>(sync_source_acc, tables);
        }
        waveform = waveform_next;
        ring_mod = (control & 0x04u) != 0u ? 1u : 0u;
        sync = (control & 0x02u) != 0u ? 1u : 0u;
        uint8_t test_next = (control & 0x08u) != 0u ? 1u : 0u;

        if (test_next != 0u && test == 0u) {
            accumulator = 0;
            uint32_t bit19 = (shift_register >> 18) & 2u;
            shift_register = (shift_register & 0x7FFFFDu) | (bit19 ^ 2u);
            noise_overwrite_delay = 200000;
        } else if (test_next == 0u) {
            clock_noise<CHIP_MODE>(test != 0u, tables);
        }
        test = test_next;
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ void clock(const ChipTablesGpu* __restrict__ tables) {
        if (test != 0u) {
            if (noise_overwrite_delay != 0) {
                noise_overwrite_delay -= 1;
                if (noise_overwrite_delay == 0) {
                    shift_register |= 0x7FFFFCu;
                    clock_noise<CHIP_MODE>(false, tables);
                }
            }
            return;
        }
        uint32_t acc_prev = accumulator;
        accumulator = (accumulator + (uint32_t)freq) & 0xFFFFFFu;
        if ((acc_prev & 0x080000u) == 0u && (accumulator & 0x080000u) != 0u) {
            clock_noise<CHIP_MODE>(true, tables);
        }
    }
};

// Lightweight modulator oscillator for Sync / Ringmod (never receives write_control_reg)
struct ModWaveDev {
    uint32_t accumulator;
    uint16_t freq;
    uint8_t msb_rising;

    __device__ __forceinline__ void reset() {
        accumulator = 0;
        freq = 0;
        msb_rising = 0;
    }

    __device__ __forceinline__ void clock() {
        uint32_t acc_prev = accumulator;
        accumulator = (accumulator + (uint32_t)freq) & 0xFFFFFFu;
        msb_rising = ((acc_prev & 0x800000u) == 0u && (accumulator & 0x800000u) != 0u) ? 1u : 0u;
    }
};

// ============================================================================
// FilterDev & ExternalFilterDev (exact port of FilterFp & ExternalFilterFp)
// ============================================================================

struct FilterDev {
    static constexpr float PI_F = 3.14159265358979323846f;
    static constexpr float CLOCK_HZ = (float)(RESID_PAL_CLOCK_HZ * 0.5);
    static constexpr float ATTENUATION = 0.50f;
    static constexpr float DIST_NONLIN = 3.3e6f;
    static constexpr float INTERMIX_LEAKS = 1.0e-4f;
    static constexpr float TYPE3_BASE_R = 1147036.4394268463f;
    static constexpr float INV_TYPE3_BASE_R = 1.0f / TYPE3_BASE_R;
    static constexpr float TYPE3_OFFSET = 274228796.97550374f;
    static constexpr float TYPE3_MIN_FET_R = 16125.154840564108f;
    static constexpr float TYPE4_K = 5.5f;
    static constexpr float TYPE4_B = 20.0f;
    static constexpr float DIST_CT = 1.0f / (RESID_SIDCAPS_6581 * CLOCK_HZ);
    static constexpr float TYPE3_STEEPNESS_CONST = -1.297136532e-05f; // exact float32(-logf(1.0066634233403395f) / 512.0f)

    float vhp;
    float vbp;
    float vlp;
    float w0_cache; // type4_w0_cache (8580) or type3_fc_kink_exp (6581)
    float inv_q;
    float volf;
    uint16_t fc;
    uint8_t res;
    uint8_t filt;
    uint8_t hp_bp_lp;
    uint8_t is_6581;

    __device__ __forceinline__ void init(bool chip_is_6581) {
        is_6581 = chip_is_6581 ? 1u : 0u;
        fc = 0;
        res = 0;
        filt = 0;
        hp_bp_lp = 0;
        volf = 1.0f;
        vhp = 0.0f;
        vbp = 0.0f;
        vlp = 0.0f;
        set_w0();
        set_q();
    }

    __device__ __forceinline__ void set_w0() {
        if (is_6581) {
            float kink = kinked_dac_dev((uint32_t)fc, RESID_GT2_VOICE_NONLINEARITY_6581, 11);
            w0_cache = TYPE3_OFFSET * expf(kink * TYPE3_STEEPNESS_CONST * RESID_FC_TO_OSC);
        } else {
            float freq = TYPE4_K * (float)fc + TYPE4_B;
            w0_cache = (2.0f * PI_F / CLOCK_HZ) * freq;
        }
    }

    __device__ __forceinline__ void set_q() {
        if (is_6581) {
            inv_q = 1.0f / (0.5f + (float)res / 20.0f);
        } else {
            inv_q = 1.0f / (0.707f + (float)res / 15.0f);
        }
    }

    __device__ __forceinline__ void write_fc_hi_only(uint8_t fc_hi) {
        uint16_t next_fc = (((uint16_t)fc_hi << 3) & 0x7F8u) | (fc & 0x07u);
        if (next_fc != fc) {
            fc = next_fc;
            set_w0();
        }
    }

    __device__ __forceinline__ void write_res_filt(uint8_t res_filt) {
        uint8_t next_res = (res_filt >> 4) & 0x0Fu;
        if (next_res != res) {
            res = next_res;
            set_q();
        }
        filt = res_filt & 0x0Fu;
    }

    __device__ __forceinline__ void write_mode_vol(uint8_t mode_vol) {
        hp_bp_lp = (mode_vol >> 4) & 0x07u;
        volf = (float)(mode_vol & 0x0Fu) * (1.0f / 15.0f);
    }

    __device__ __forceinline__ float type3_w0(float dist) const {
        float fetresistance = w0_cache;
        if (dist > 0.0f) {
            fetresistance *= fastexp_dev(dist * TYPE3_STEEPNESS_CONST);
        }
        float dyn_r = TYPE3_MIN_FET_R + fetresistance;
        float inv_r = (TYPE3_BASE_R + dyn_r) / (TYPE3_BASE_R * dyn_r);
        return DIST_CT * inv_r;
    }

    __device__ __forceinline__ float waveshaper1(float value) const {
        if (value > DIST_NONLIN) {
            value -= (value - DIST_NONLIN) * 0.5f;
        }
        return value;
    }

    __device__ __forceinline__ float settle_dc(float voice1_dc) {
        if ((filt & 1u) != 0u) {
            vbp = 0.0f;
            vhp = 0.0f;
            vlp = is_6581 ? (-voice1_dc * 0.85f) : (-voice1_dc);
            float vf = ((hp_bp_lp & 1u) != 0u) ? vlp : 0.0f;
            vf *= volf;
            if (is_6581) {
                vf = waveshaper1(vf);
            }
            return vf;
        } else {
            vbp = 0.0f;
            vhp = 0.0f;
            vlp = 0.0f;
            float vf = voice1_dc * volf;
            if (is_6581) {
                vf = waveshaper1(vf);
            }
            return vf;
        }
    }

    // Note: Specialized CHIP_MODE == 1 (8580) and CHIP_MODE == 2 (6581) kernels always program
    // master volume = 15 (volf == 1.0f), so the redundant vf *= volf multiply is elided there.
    template <int CHIP_MODE>
    __device__ __forceinline__ float clock_v1(float voice1) {
        float vi = ((filt & 1u) != 0u) ? voice1 : 0.0f;
        float vf = ((filt & 1u) == 0u) ? voice1 : 0.0f;

        if ((hp_bp_lp & 1u) != 0u) vf += vlp;
        if ((hp_bp_lp & 2u) != 0u) vf += vbp;
        if ((hp_bp_lp & 4u) != 0u) vf += vhp;

        const bool use_6581 = (CHIP_MODE == 2) || (CHIP_MODE == 0 && is_6581 != 0u);
        if (use_6581) {
            vlp -= vbp * type3_w0(vbp);
            vbp -= vhp * type3_w0(vhp);
            vhp = (vbp * inv_q - vlp - vi * 0.85f) * ATTENUATION;

            if ((hp_bp_lp & 1u) != 0u) vlp += vf * INTERMIX_LEAKS;
            if ((hp_bp_lp & 2u) != 0u) vbp += vf * INTERMIX_LEAKS;
            if ((hp_bp_lp & 4u) != 0u) vhp += vf * INTERMIX_LEAKS;

            if (CHIP_MODE == 0) vf *= volf;
            vf = waveshaper1(vf);
        } else {
            vlp += vbp * w0_cache;
            vbp += vhp * w0_cache;
            vhp = -vbp * inv_q - vlp - vi;
            if (CHIP_MODE == 0) vf *= volf;
        }
        return vf;
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ float clock_3v(float v1, float v2, float v3) {
        float vi = 0.0f;
        float vf = 0.0f;
        if ((filt & 1u) != 0u) vi += v1; else vf += v1;
        if ((filt & 2u) != 0u) vi += v2; else vf += v2;
        if ((filt & 4u) != 0u) vi += v3; else vf += v3;

        if ((hp_bp_lp & 1u) != 0u) vf += vlp;
        if ((hp_bp_lp & 2u) != 0u) vf += vbp;
        if ((hp_bp_lp & 4u) != 0u) vf += vhp;

        const bool use_6581 = (CHIP_MODE == 2) || (CHIP_MODE == 0 && is_6581 != 0u);
        if (use_6581) {
            vlp -= vbp * type3_w0(vbp);
            vbp -= vhp * type3_w0(vhp);
            vhp = (vbp * inv_q - vlp - vi * 0.85f) * ATTENUATION;

            if ((hp_bp_lp & 1u) != 0u) vlp += vf * INTERMIX_LEAKS;
            if ((hp_bp_lp & 2u) != 0u) vbp += vf * INTERMIX_LEAKS;
            if ((hp_bp_lp & 4u) != 0u) vhp += vf * INTERMIX_LEAKS;

            if (CHIP_MODE == 0) vf *= volf;
            vf = waveshaper1(vf);
        } else {
            vlp += vbp * w0_cache;
            vbp += vhp * w0_cache;
            vhp = -vbp * inv_q - vlp - vi;
            if (CHIP_MODE == 0) vf *= volf;
        }
        return vf;
    }
};

struct ExtFiltRampCoeffs {
    float lx, ld;
    float hh, hx, hd;
    float sh, sx, sd;
};

__device__ __noinline__ void compute_extfilt_ramp_pair(
    uint32_t n_lo,
    uint32_t n_hi,
    ExtFiltRampCoeffs* __restrict__ out_lo,
    ExtFiltRampCoeffs* __restrict__ out_hi
) {
    const float clock_hz = (float)(RESID_PAL_CLOCK_HZ * 0.5);
    const float whp = 100.0f / clock_hz;
    const float wlp = RESID_EXT_PASS_FREQ * 2.0f * 3.14159265358979323846f / clock_hz;

    // Exact basis-vector evolution for (vlp - vhp = 1), (x0 - vlp = 1), and (dv = 1)
    // Tracking dh_decay = 1 - (1 - whp)^k directly avoids cancellation near 1.0 in float.
    float d_hh = 0.0f, s_h = 0.0f;
    float l_x = 0.0f, h_x = 0.0f, s_x = 0.0f;
    float l_d = 0.0f, h_d = 0.0f, s_d = 0.0f;

    for (uint32_t c = 0; c < n_hi; ++c) {
        d_hh += whp * (1.0f - d_hh);
        s_h  += (1.0f - d_hh);

        const float dvhp_x = whp * (l_x - h_x);
        const float dvlp_x = wlp * (1.0f - l_x);
        l_x += dvlp_x;
        h_x += dvhp_x;
        s_x += (l_x - h_x);

        const float dvhp_d = whp * (l_d - h_d);
        const float dvlp_d = wlp * ((float)c - l_d);
        l_d += dvlp_d;
        h_d += dvhp_d;
        s_d += (l_d - h_d);

        if (c + 1u == n_lo) {
            out_lo->lx = l_x; out_lo->ld = l_d;
            out_lo->hh = d_hh; out_lo->hx = h_x; out_lo->hd = h_d;
            out_lo->sh = s_h; out_lo->sx = s_x; out_lo->sd = s_d;
        }
    }
    out_hi->lx = l_x; out_hi->ld = l_d;
    out_hi->hh = d_hh; out_hi->hx = h_x; out_hi->hd = h_d;
    out_hi->sh = s_h; out_hi->sx = s_x; out_hi->sd = s_d;
}

struct ExternalFilterDev {
    static constexpr float CLOCK_HZ = (float)(RESID_PAL_CLOCK_HZ * 0.5);
    static constexpr float W0HP = 100.0f / CLOCK_HZ;
    static constexpr float W0LP = RESID_EXT_PASS_FREQ * 2.0f * 3.14159265358979323846f / CLOCK_HZ;

    float vlp;
    float vhp;

    __device__ __forceinline__ void reset_with_dc(float dc) {
        vlp = dc;
        vhp = dc;
    }

    __device__ __forceinline__ void clock(float vi) {
        float dvlp = W0LP * (vi - vlp);
        float dvhp = W0HP * (vlp - vhp);
        vlp += dvlp;
        vhp += dvhp;
    }

    __device__ __forceinline__ float clock_ramp_n(float x0, float dv, const ExtFiltRampCoeffs& c) {
        const float dh = vlp - vhp;
        const float dx = x0 - vlp;
        const float sum = fmaf(c.sh, dh, fmaf(c.sx, dx, c.sd * dv));
        vlp = fmaf(c.lx, dx, fmaf(c.ld, dv, vlp));
        vhp = fmaf(c.hh, dh, fmaf(c.hx, dx, fmaf(c.hd, dv, vhp)));
        return sum;
    }

    __device__ __forceinline__ float output() const {
        return vlp - vhp;
    }
};

// ============================================================================
// 4th-Order Butterworth AA Low-Pass (Constant-Memory Presets, Zero FP64 / Stack)
// ============================================================================

// Exact IEEE-754 float coefficients computed from double precision formula:
// [0]: <= 43023 Hz (fc = 0.43 * sr -> constant fc/fs = 0.1075 for 8k..32k/22050)
// [1]: 44100 Hz
// [2]: 48000 Hz
__constant__ float c_bw_presets[3][10] = {
    { 0.0695875958f, 0.139175192f, 0.0695875958f, -0.989358783f, 0.267709196f,
      0.088588275f,  0.17717655f,  0.088588275f,  -1.25950015f,  0.613853335f },
    { 0.0668607056f, 0.133721411f, 0.0668607056f, -1.00995731f,  0.277400196f,
      0.0848103613f, 0.169620723f, 0.0848103613f, -1.28109396f,  0.6203354f   },
    { 0.0582429245f, 0.116485849f, 0.0582429245f, -1.07783329f,  0.310804993f,
      0.0729733706f, 0.145946741f, 0.0729733706f, -1.35043228f,  0.642325759f }
};

__device__ __forceinline__ void compute_butterworth_4x_coeffs_f32(uint32_t target_sr, float* __restrict__ c) {
    const float sr = (target_sr > 8000u) ? (float)target_sr : 8000.0f;
    const float fs = 4.0f * sr;
    float fc = fminf(0.43f * sr, 18500.0f);
    fc = fminf(fmaxf(fc, 20.0f), fs * 0.48f);
    const float w0 = 2.0f * 3.14159265358979323846f * fc / fs;
    float sin_w0, cos_w0;
    __sincosf(w0, &sin_w0, &cos_w0);
    const float inv_2q0 = 1.0f / (2.0f * 0.54119610f);
    const float inv_2q1 = 1.0f / (2.0f * 1.30656296f);

    const float alpha0 = sin_w0 * inv_2q0;
    const float inv_a0_0 = 1.0f / (1.0f + alpha0);
    const float b0_0 = ((1.0f - cos_w0) * 0.5f) * inv_a0_0;
    c[0] = b0_0;
    c[1] = (1.0f - cos_w0) * inv_a0_0;
    c[2] = b0_0;
    c[3] = (-2.0f * cos_w0) * inv_a0_0;
    c[4] = (1.0f - alpha0) * inv_a0_0;

    const float alpha1 = sin_w0 * inv_2q1;
    const float inv_a0_1 = 1.0f / (1.0f + alpha1);
    const float b0_1 = ((1.0f - cos_w0) * 0.5f) * inv_a0_1;
    c[5] = b0_1;
    c[6] = (1.0f - cos_w0) * inv_a0_1;
    c[7] = b0_1;
    c[8] = (-2.0f * cos_w0) * inv_a0_1;
    c[9] = (1.0f - alpha1) * inv_a0_1;
}

__device__ __forceinline__ const float* get_butterworth_4x_coeffs(uint32_t sample_rate, float* __restrict__ s_bw_fallback) {
    if (sample_rate == 48000u) return c_bw_presets[2];
    if (sample_rate == 44100u) return c_bw_presets[1];
    if (sample_rate <= 43023u) return c_bw_presets[0];
    if (threadIdx.x == 0) {
        compute_butterworth_4x_coeffs_f32(sample_rate, s_bw_fallback);
    }
    __syncthreads();
    return s_bw_fallback;
}

struct ButterworthStateDev {
    float z1_1, z1_2;
    float z2_1, z2_2;

    __device__ __forceinline__ void reset() {
        z1_1 = 0.0f;
        z1_2 = 0.0f;
        z2_1 = 0.0f;
        z2_2 = 0.0f;
    }

    __device__ __forceinline__ float process(float x, const float* __restrict__ c) {
        float y1 = c[0] * x + z1_1;
        z1_1 = c[1] * x - c[3] * y1 + z1_2;
        z1_2 = c[2] * x - c[4] * y1;

        float y2 = c[5] * y1 + z2_1;
        z2_1 = c[6] * y1 - c[8] * y2 + z2_2;
        z2_2 = c[7] * y1 - c[9] * y2;
        return y2;
    }
};

// ============================================================================
// Dry Voice Step Helper (1-Voice + Modulator, Zero-FP64 Bresenham & Zero-Load 8580)
// ============================================================================

struct DryVoiceDev {
    WaveformGeneratorDev wave;
    EnvelopeGeneratorDev env;
    ModWaveDev mod_wave;
    uint32_t cyc_base;
    uint32_t cyc_rem_step;
    uint32_t cyc_den;
    uint32_t cyc_rem_acc;
    float rm_ratio;
    uint8_t need_mod;
    uint8_t has_noise;

    __device__ __forceinline__ void init(
        uint32_t synth_sr,
        float ring_mod_ratio,
        bool has_mod,
        bool any_noise
    ) {
        wave.reset();
        env.reset();
        mod_wave.reset();
        // Exact rational PAL clock: 985248.4 / synth_sr = 9852484 / (10 * synth_sr)
        const uint32_t den = 10u * synth_sr;
        cyc_den = den;
        cyc_base = 9852484u / den;
        cyc_rem_step = 9852484u % den;
        cyc_rem_acc = 0u;
        rm_ratio = (ring_mod_ratio > 0.01f) ? ring_mod_ratio : 1.0f;
        need_mod = has_mod ? 1u : 0u;
        has_noise = any_noise ? 1u : 0u;
    }

    template <int CHIP_MODE>
    __device__ __forceinline__ void write_frame_regs(
        uint8_t ctrl,
        uint16_t freq,
        uint16_t pw_raw,
        uint8_t ad,
        uint8_t sr,
        const ChipTablesGpu* __restrict__ tables
    ) {
        const uint16_t pw = pw_raw & 0x0FFEu;
        env.write_attack_decay(ad);
        env.write_sustain_release(sr);
        wave.pw = pw & 0x0FFFu;

        if ((ctrl & 0x02u) != 0u) {
            float cf = rintf((float)freq * rm_ratio);
            cf = fminf(fmaxf(cf, 1.0f), 65535.0f);
            wave.freq = (uint16_t)cf;
            mod_wave.freq = freq;
        } else {
            wave.freq = freq;
            if (need_mod) {
                float mf = rintf((float)freq * rm_ratio);
                mf = fminf(fmaxf(mf, 1.0f), 65535.0f);
                mod_wave.freq = (uint16_t)mf;
            }
        }
        wave.write_control_reg<CHIP_MODE>(mod_wave.accumulator, ctrl, tables);
        env.write_control_reg(ctrl);
    }

    // Returns dry voice sample in raw SID units (or scaled by RESID_INV_FULL_SCALE if SCALE_OUT=true)
    template <int CHIP_MODE, bool SCALE_OUT, bool O1_SAW_TRI = true>
    __device__ __forceinline__ float clock_dry_sample(
        const ChipTablesGpu* __restrict__ tables,
        float* env_peak_acc
    ) {
        cyc_rem_acc += cyc_rem_step;
        uint32_t n_cycles = cyc_base;
        if (cyc_rem_acc >= cyc_den) {
            cyc_rem_acc -= cyc_den;
            n_cycles += 1u;
        }
        const float inv_nc = (n_cycles < 32u) ? c_inv_u32[n_cycles] : (1.0f / (float)n_cycles);

        float acc_out = 0.0f;
        float ep_local = *env_peak_acc;

        const bool env_const = (env.rate_counter + (int32_t)n_cycles < env.rate_period);

        if (env_const) {
            env.rate_counter += (int32_t)n_cycles;
            const float e = env.envelope_counter_dac;
            if (e > ep_local) ep_local = e;

            if (!need_mod && !has_noise && wave.test == 0u) {
                const uint32_t f32 = (uint32_t)wave.freq;
                uint32_t acc = wave.accumulator;
                const uint8_t wf = wave.waveform;
                const uint32_t pw32 = (uint32_t)wave.pw;
                if (wf == 0u || wf > 7u) {
                    acc = (acc + f32 * n_cycles) & 0xFFFFFFu;
                    acc_out = wave.previous_dac * (float)n_cycles * e;
                } else if (CHIP_MODE == 1 && wf == 4u) {
                    // O(1) cycle-exact MOS 8580 Pulse: count how many steps in [acc+f32, acc+n_cycles*f32] mod 2^24 are >= (pw<<12)
                    const uint32_t acc0 = acc;
                    const uint32_t acc_end = (acc0 + f32 * n_cycles) & 0xFFFFFFu;
                    const uint32_t pw_sh = pw32 << 12;
                    uint32_t hi_cnt = 0u;
                    if (f32 == 0u) {
                        hi_cnt = (acc0 >= pw_sh) ? n_cycles : 0u;
                    } else {
                        const uint32_t a1 = (acc0 + f32) & 0xFFFFFFu;
                        const uint32_t steps_to_wrap = (0xFFFFFFu - a1) / f32 + 1u;
                        const uint32_t m1 = (n_cycles < steps_to_wrap) ? n_cycles : steps_to_wrap;
                        if (a1 >= pw_sh) {
                            hi_cnt += m1;
                        } else {
                            const uint32_t last1 = a1 + (m1 - 1u) * f32;
                            if (last1 >= pw_sh) {
                                const uint32_t k0 = (pw_sh - a1 + f32 - 1u) / f32;
                                hi_cnt += (m1 - k0);
                            }
                        }
                        const uint32_t m2 = n_cycles - m1;
                        if (m2 > 0u) {
                            const uint32_t a2 = (a1 + m1 * f32) & 0xFFFFFFu;
                            if (a2 >= pw_sh) {
                                hi_cnt += m2;
                            } else {
                                const uint32_t last2 = a2 + (m2 - 1u) * f32;
                                if (last2 >= pw_sh) {
                                    const uint32_t k0 = (pw_sh - a2 + f32 - 1u) / f32;
                                    hi_cnt += (m2 - k0);
                                }
                            }
                        }
                    }
                    acc = acc_end;
                    acc_out = ((float)hi_cnt * 4095.0f - (float)n_cycles * 2048.0f) * e;
                } else if (CHIP_MODE == 1 && O1_SAW_TRI && (wf == 2u || wf == 1u) && n_cycles <= 255u) {
                    // Frequency-independent O(1) arithmetic-series sum for MOS 8580 Saw (wf==2) & Tri (wf==1)
                    if (f32 == 0u) {
                        const uint32_t p0 = acc >> 12;
                        const uint32_t v0 = (wf == 2u)
                            ? p0
                            : (((p0 & 0x800u) ? ((~p0) & 0x7FFu) : (p0 & 0x7FFu)) << 1);
                        acc_out = ((float)(n_cycles * v0) - (float)n_cycles * 2048.0f) * e;
                    } else {
                        float psum = 0.0f;
                        uint32_t cur = (acc + f32) & 0xFFFFFFu;
                        uint32_t rem = n_cycles;
                        #pragma unroll 1
                        for (int seg = 0; seg < 3 && rem > 0u; ++seg) {
                            const bool tri_rise = (wf == 1u) && (cur < 0x800000u);
                            const uint32_t limit = tri_rise ? 0x7FFFFFu : 0xFFFFFFu;
                            const uint32_t max_len = (limit - cur) / f32 + 1u;
                            const uint32_t len = (rem < max_len) ? rem : max_len;
                            const float mid = (float)cur + 0.5f * (float)(len - 1u) * (float)f32;
                            float v;
                            if (wf == 2u) {
                                v = mid * (1.0f / 4096.0f) - 0.5f;
                            } else if (tri_rise) {
                                v = mid * (1.0f / 2048.0f) - 1.0f;
                            } else {
                                v = (16777215.0f - mid) * (1.0f / 2048.0f) - 1.0f;
                            }
                            psum += (float)len * v;
                            cur = (cur + len * f32) & 0xFFFFFFu;
                            rem -= len;
                        }
                        acc = (acc + f32 * n_cycles) & 0xFFFFFFu;
                        acc_out = (psum - (float)n_cycles * 2048.0f) * e;
                    }
                } else if (CHIP_MODE == 1 && wf >= 3u && wf <= 7u) {
                    // O(1) cycle-exact MOS 8580 Combined Waveforms (ST/PT/PS/PST) for 0 or 1 phase boundaries
                    const uint32_t a1 = (acc + f32) & 0xFFFFFFu;
                    const uint32_t span = (a1 & 0xFFFu) + (n_cycles - 1u) * f32;
                    if (span < 4096u) {
                        const uint32_t p0 = a1 >> 12;
                        acc = (acc + f32 * n_cycles) & 0xFFFFFFu;
                        float w0;
                        if (wf >= 5u && p0 < pw32) {
                            w0 = -2048.0f;
                        } else {
                            const uint32_t idx = (wf >= 5u) ? (uint32_t)(wf + 3u) : (uint32_t)(wf - 1u);
                            w0 = __ldg(&tables->wftable[idx * 4096u + p0]);
                        }
                        acc_out = w0 * (float)n_cycles * e;
                    } else if (span < 8192u && f32 > 0u) {
                        const uint32_t p0 = a1 >> 12;
                        const uint32_t p1 = (p0 + 1u) & 0xFFFu;
                        const uint32_t m_first = (4096u - (a1 & 0xFFFu) + f32 - 1u) / f32;
                        const uint32_t m_sec = n_cycles - m_first;
                        acc = (acc + f32 * n_cycles) & 0xFFFFFFu;
                        const uint32_t base_wf = (uint32_t)(wf - 1u);
                        const uint32_t hi_wf = (uint32_t)(wf + 3u);
                        float w0;
                        if (wf >= 5u && p0 < pw32) {
                            w0 = -2048.0f;
                        } else {
                            const uint32_t idx0 = (wf >= 5u) ? hi_wf : base_wf;
                            w0 = __ldg(&tables->wftable[idx0 * 4096u + p0]);
                        }
                        float w1;
                        if (wf >= 5u && p1 < pw32) {
                            w1 = -2048.0f;
                        } else {
                            const uint32_t idx1 = (wf >= 5u) ? hi_wf : base_wf;
                            w1 = __ldg(&tables->wftable[idx1 * 4096u + p1]);
                        }
                        acc_out = (w0 * (float)m_first + w1 * (float)m_sec) * e;
                    } else {
                        float wsum = 0.0f;
                        for (uint32_t c = 0; c < n_cycles; ++c) {
                            acc = (acc + f32) & 0xFFFFFFu;
                            const uint32_t phase = acc >> 12;
                            if (wf >= 5u && phase < pw32) {
                                wsum -= 2048.0f;
                            } else {
                                const uint32_t idx = (wf >= 5u) ? (uint32_t)(wf + 3u) : (uint32_t)(wf - 1u);
                                wsum += __ldg(&tables->wftable[idx * 4096u + phase]);
                            }
                        }
                        acc_out = wsum * e;
                    }
                } else {
                    float wsum = 0.0f;
                    for (uint32_t c = 0; c < n_cycles; ++c) {
                        acc = (acc + f32) & 0xFFFFFFu;
                        const uint32_t phase = acc >> 12;
                        const uint32_t idx = (wf >= 4u && phase >= pw32)
                            ? (uint32_t)(wf + 3u)
                            : (uint32_t)(wf - 1u);
                        wsum += __ldg(&tables->wftable[idx * 4096u + phase]);
                    }
                    acc_out = wsum * e;
                }
                wave.accumulator = acc;
            } else if (!need_mod && wave.test == 0u && wave.waveform == 8u) {
                // O(1) cycle-exact Noise (wf == 8) when <= 1 bit-19 rising edge occurs in n_cycles
                const uint32_t f32 = (uint32_t)wave.freq;
                uint32_t acc = wave.accumulator;
                const uint32_t adv = f32 * n_cycles;
                if (f32 == 0u) {
                    acc_out = wave.previous_dac * (float)n_cycles * e;
                } else if (adv < 0x100000u) {
                    const uint32_t u0 = acc & 0x0FFFFFu;
                    const uint32_t edge = (u0 < 0x080000u) ? 0x080000u : 0x180000u;
                    const uint32_t u_end = u0 + adv;
                    if (u_end >= edge) {
                        const uint32_t m_before = (edge - u0 - 1u) / f32;
                        const float dac0 = wave.previous_dac;
                        wave.clock_noise<CHIP_MODE>(true, tables);
                        const float dac1 = wave.previous_dac;
                        const uint32_t m_after = n_cycles - m_before;
                        acc_out = (dac0 * (float)m_before + dac1 * (float)m_after) * e;
                    } else {
                        acc_out = wave.previous_dac * (float)n_cycles * e;
                    }
                    acc = (acc + adv) & 0xFFFFFFu;
                } else {
                    float wsum = 0.0f;
                    wave.accumulator = acc;
                    for (uint32_t c = 0; c < n_cycles; ++c) {
                        wave.clock<CHIP_MODE>(tables);
                        wsum += wave.previous_dac;
                    }
                    acc = wave.accumulator;
                    acc_out = wsum * e;
                }
                wave.accumulator = acc;
            } else if (!has_noise && wave.test == 0u) {
                // Fast Sync/Ringmod path without noise shift-register or test-bit checks
                const uint32_t f32 = (uint32_t)wave.freq;
                const uint32_t mf32 = (uint32_t)mod_wave.freq;
                uint32_t acc = wave.accumulator;
                uint32_t macc = mod_wave.accumulator;
                const uint8_t wf = wave.waveform;
                const uint32_t pw32 = (uint32_t)wave.pw;
                const bool do_sync = (wave.sync != 0u);
                const bool do_rm = ((wf & 3u) == 1u && wave.ring_mod != 0u);
                float wsum = 0.0f;
                for (uint32_t c = 0; c < n_cycles; ++c) {
                    acc = (acc + f32) & 0xFFFFFFu;
                    const uint32_t mprev = macc;
                    macc = (macc + mf32) & 0xFFFFFFu;
                    if (do_sync && (mprev & 0x800000u) == 0u && (macc & 0x800000u) != 0u) {
                        acc = 0u;
                    }
                    if (wf == 0u || wf > 7u) {
                        wsum += wave.previous_dac;
                    } else {
                        uint32_t phase = acc >> 12;
                        const bool pulse_hi = (phase >= pw32);
                        if (do_rm && (macc & 0x800000u) != 0u) {
                            phase ^= 0x800u;
                        }
                        if (CHIP_MODE == 1 && wf >= 5u && !pulse_hi) {
                            wsum -= 2048.0f;
                        } else if (CHIP_MODE == 1 && wf == 1u) {
                            const uint32_t tri = ((phase & 0x800u) ? ((~phase) & 0x7FFu) : (phase & 0x7FFu)) << 1;
                            wsum += (float)tri - 2048.0f;
                        } else {
                            const uint32_t idx = (wf >= 4u && pulse_hi)
                                ? (uint32_t)(wf + 3u)
                                : (uint32_t)(wf - 1u);
                            wsum += __ldg(&tables->wftable[idx * 4096u + phase]);
                        }
                    }
                }
                wave.accumulator = acc;
                mod_wave.accumulator = macc;
                acc_out = wsum * e;
            } else {
                float wsum = 0.0f;
                for (uint32_t c = 0; c < n_cycles; ++c) {
                    wave.clock<CHIP_MODE>(tables);
                    if (need_mod) {
                        mod_wave.clock();
                        if (mod_wave.msb_rising != 0u && wave.sync != 0u) {
                            wave.accumulator = 0;
                        }
                    }
                    wsum += wave.output<CHIP_MODE>(mod_wave.accumulator, tables);
                }
                acc_out = wsum * e;
            }
        } else {
            for (uint32_t c = 0; c < n_cycles; ++c) {
                env.clock<CHIP_MODE>(tables);
                wave.clock<CHIP_MODE>(tables);
                if (need_mod) {
                    mod_wave.clock();
                    if (mod_wave.msb_rising != 0u && wave.sync != 0u) {
                        wave.accumulator = 0;
                    }
                }
                const float e = env.envelope_counter_dac;
                if (e > ep_local) ep_local = e;
                acc_out += wave.output<CHIP_MODE>(mod_wave.accumulator, tables) * e;
            }
        }

        *env_peak_acc = ep_local;
        const float avg = acc_out * inv_nc;
        return SCALE_OUT ? (avg * RESID_INV_FULL_SCALE) : avg;
    }
};

// ============================================================================
// Templated Fused Implementation (CHIP_MODE: 0=dynamic, 1=8580, 2=6581)
// ============================================================================

template <int CHIP_MODE, int AA_MODE>
__device__ __forceinline__ void resid_fp_render_fused_impl(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ env_peak_out,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation_arg,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    const int32_t aa_decimation = (AA_MODE == 1) ? 1 : ((AA_MODE == 2) ? 0 : aa_decimation_arg);
    __shared__ float s_bw[10];
    const float* bw_coeffs = (aa_decimation != 0)
        ? get_butterworth_4x_coeffs(sample_rate, s_bw)
        : nullptr;

    const int32_t os = (aa_decimation != 0) ? 4 : 1;
    const uint32_t synth_sr = (uint32_t)sample_rate * (uint32_t)os;
    // Exact rational filter clock: (985248.4 * 0.5) / synth_sr = 4926242 / (10 * synth_sr)
    const uint32_t fcyc_den = 10u * synth_sr;
    const uint32_t fcyc_base = 4926242u / fcyc_den;
    const uint32_t fcyc_rem_step = 4926242u % fcyc_den;
    const uint32_t fcyc_lo = (fcyc_base < 1u) ? 1u : fcyc_base;
    const uint32_t fcyc_hi = fcyc_base + 1u;
    const bool fast_23 = (CHIP_MODE == 1) && (fcyc_lo == 2u && fcyc_hi == 3u);

    __shared__ ExtFiltRampCoeffs s_ef_ramp[2];
    if (CHIP_MODE != 2 && !fast_23) {
        if (threadIdx.x == 0) {
            compute_extfilt_ramp_pair(fcyc_lo, fcyc_hi, &s_ef_ramp[0], &s_ef_ramp[1]);
        }
        __syncthreads();
    }

    const int32_t note_idx = (int32_t)(blockIdx.x * blockDim.x + threadIdx.x);
    if (note_idx >= batch_size) {
        return;
    }

    const uint8_t flags = note_flags[note_idx];
    const bool voice_filtered = (flags & RESID_FLAG_VOICE_FILTERED) != 0u;
    const bool is_6581 = (CHIP_MODE == 2) ? true : ((CHIP_MODE == 1) ? false : ((flags & RESID_FLAG_IS_6581) != 0u));
    const bool trim_f0 = (flags & RESID_FLAG_TRIM_TEST_F0) != 0u && (n_out_samples > samples_per_frame);
    const bool do_peak_norm = (flags & RESID_FLAG_PEAK_NORM) != 0u;

    const ChipTablesGpu* tables = is_6581 ? tables_6581 : tables_8580;
    const float voice_dc = (CHIP_MODE == 1) ? 0.0f : __ldg(&tables->voice_dc);

    const int32_t n_frames_raw = (note_n_frames != nullptr) ? note_n_frames[note_idx] : max_frames;
    const int32_t n_frames = (n_frames_raw > 0) ? ((n_frames_raw <= max_frames) ? n_frames_raw : max_frames) : 1;

    const size_t f_base = (size_t)note_idx * (size_t)max_frames;
    const uint8_t* n_ctrl  = frames_ctrl  + f_base;
    const uint16_t* n_freq = frames_freq  + f_base;
    const uint16_t* n_pw   = frames_pw    + f_base;
    const uint8_t* n_ad    = frames_ad    + f_base;
    const uint8_t* n_sr    = frames_sr    + f_base;
    const uint8_t* n_cut   = frames_cut   + f_base;
    const uint8_t* n_res   = frames_res   + f_base;
    const uint8_t* n_fmode = frames_fmode + f_base;

    bool need_mod = false;
    int32_t last_noise_frame = -1;
    for (int32_t f = 0; f < n_frames; ++f) {
        const uint8_t c = n_ctrl[f];
        if ((c & 0x06u) != 0u) need_mod = true;
        if ((c & 0x80u) != 0u) last_noise_frame = f;
    }

    const int32_t spf_dry = ((samples_per_frame > 1) ? samples_per_frame : 1) * os;
    const int32_t n_dry_samples = n_out_samples * os;

    DryVoiceDev voice;
    voice.init(synth_sr, ring_mod_ratio[note_idx], need_mod, last_noise_frame >= 0);

    FilterDev filter;
    filter.init(is_6581);

    ExternalFilterDev extfilt;
    if (!voice_filtered) {
        filter.write_res_filt(0x00u);
        filter.write_mode_vol(0x0Fu);
        float dc_out = filter.settle_dc(voice_dc);
        extfilt.reset_with_dc(dc_out);
    } else {
        filter.fc = 0u;
        filter.write_fc_hi_only(n_cut[0]);
        filter.set_w0();
        const uint8_t vmask0 = ((n_fmode[0] & 0x80u) != 0u && (n_fmode[0] & 0x01u) != 0u) ? 0x01u : 0x00u;
        filter.write_res_filt((uint8_t)((n_res[0] << 4) | vmask0));
        filter.set_q();
        filter.write_mode_vol((uint8_t)((n_fmode[0] & 0x70u) | 0x0Fu));
        float dc_out = filter.settle_dc(voice_dc);
        extfilt.reset_with_dc(dc_out);
    }

    ButterworthStateDev aa_lp;
    aa_lp.reset();

    uint32_t fcyc_rem_acc = 0u;

    float env_peak_raw = 0.0f;
    float out_peak = 0.0f;

    voice.write_frame_regs<CHIP_MODE>(n_ctrl[0], n_freq[0], n_pw[0], n_ad[0], n_sr[0], tables);
    float dry_curr = (n_dry_samples > 0) ? voice.clock_dry_sample<CHIP_MODE, false, (AA_MODE != 1)>(tables, &env_peak_raw) : 0.0f;

    float* out_ptr = out_samples + (size_t)note_idx * (size_t)out_note_stride;
    const bool use_vec4 = (out_sample_stride == 1 && !trim_f0 && (((uintptr_t)out_ptr & 15u) == 0u));
    float4 v4_buf;

    for (int32_t f = 0; f < n_frames; ++f) {
        const int32_t i_start = f * spf_dry;
        if (i_start >= n_dry_samples) break;
        const int32_t i_end = ((f + 1 < n_frames) && (i_start + spf_dry < n_dry_samples))
            ? (i_start + spf_dry)
            : n_dry_samples;

        if (f > last_noise_frame) {
            voice.has_noise = 0u;
        }
        if (f > 0 && voice_filtered) {
            filter.write_fc_hi_only(n_cut[f]);
            const uint8_t vmask = ((n_fmode[f] & 0x80u) != 0u && (n_fmode[f] & 0x01u) != 0u) ? 0x01u : 0x00u;
            filter.write_res_filt((uint8_t)((n_res[f] << 4) | vmask));
            filter.write_mode_vol((uint8_t)((n_fmode[f] & 0x70u) | 0x0Fu));
        }

        for (int32_t i = i_start; i < i_end; ++i) {
            const int32_t next_i = i + 1;
            float dry_next = dry_curr;
            if (next_i < n_dry_samples) {
                if (next_i == i_end && (f + 1) < n_frames) {
                    voice.write_frame_regs<CHIP_MODE>(
                        n_ctrl[f + 1], n_freq[f + 1], n_pw[f + 1], n_ad[f + 1], n_sr[f + 1], tables
                    );
                }
                dry_next = voice.clock_dry_sample<CHIP_MODE, false, (AA_MODE != 1)>(tables, &env_peak_raw);
            }

            fcyc_rem_acc += fcyc_rem_step;
            uint32_t n_cyc = fcyc_lo;
            if (fcyc_rem_acc >= fcyc_den) {
                fcyc_rem_acc -= fcyc_den;
                n_cyc = fcyc_hi;
            }
            const float inv_nc = (n_cyc < 32u) ? c_inv_u32[n_cyc] : (1.0f / (float)n_cyc);

            const float x0 = dry_curr + voice_dc;
            const float x1 = dry_next + voice_dc;
            const float dv = (x1 - x0) * inv_nc;

            float sum;
            if (!voice_filtered && !is_6581) {
                if (fast_23) {
                    extfilt.clock(x0);
                    sum = extfilt.output();
                    extfilt.clock(x0 + dv);
                    sum += extfilt.output();
                    if (n_cyc == 3u) {
                        extfilt.clock(x0 + dv + dv);
                        sum += extfilt.output();
                    }
                } else {
                    sum = extfilt.clock_ramp_n(x0, dv, s_ef_ramp[(n_cyc != fcyc_lo) ? 1 : 0]);
                }
            } else if (fast_23) {
                float fout = filter.clock_v1<CHIP_MODE>(x0);
                extfilt.clock(fout);
                sum = extfilt.output();
                fout = filter.clock_v1<CHIP_MODE>(x0 + dv);
                extfilt.clock(fout);
                sum += extfilt.output();
                if (n_cyc == 3u) {
                    fout = filter.clock_v1<CHIP_MODE>(x0 + dv + dv);
                    extfilt.clock(fout);
                    sum += extfilt.output();
                }
            } else {
                float v = x0;
                sum = 0.0f;
                for (uint32_t c = 0; c < n_cyc; ++c) {
                    const float fout = filter.clock_v1<CHIP_MODE>(v);
                    extfilt.clock(fout);
                    sum += extfilt.output();
                    v += dv;
                }
            }
            const float sample = (sum * inv_nc) * RESID_INV_FULL_SCALE;

            if (aa_decimation != 0) {
                const float y = aa_lp.process(sample, bw_coeffs);
                if ((i & 3) == 3) {
                    const int32_t out_idx = i >> 2;
                    if (out_idx < n_out_samples) {
                        if (use_vec4) {
                            const int32_t lane = out_idx & 3;
                            if (lane == 0) v4_buf.x = y;
                            else if (lane == 1) v4_buf.y = y;
                            else if (lane == 2) v4_buf.z = y;
                            else {
                                v4_buf.w = y;
                                ((float4*)out_ptr)[out_idx >> 2] = v4_buf;
                            }
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        } else if (!trim_f0) {
                            out_ptr[(size_t)out_idx * (size_t)out_sample_stride] = y;
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        } else if (out_idx >= samples_per_frame) {
                            out_ptr[(size_t)(out_idx - samples_per_frame) * (size_t)out_sample_stride] = y;
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        }
                    }
                }
            } else {
                if (!trim_f0) {
                    out_ptr[(size_t)i * (size_t)out_sample_stride] = sample;
                    const float ay = fabsf(sample);
                    if (ay > out_peak) out_peak = ay;
                } else if (i >= samples_per_frame) {
                    out_ptr[(size_t)(i - samples_per_frame) * (size_t)out_sample_stride] = sample;
                    const float ay = fabsf(sample);
                    if (ay > out_peak) out_peak = ay;
                }
            }

            dry_curr = dry_next;
        }
    }

    if (aa_decimation != 0 && use_vec4) {
        const int32_t rem = n_out_samples & 3;
        const int32_t base = n_out_samples & ~3;
        if (rem >= 1) out_ptr[base + 0] = v4_buf.x;
        if (rem >= 2) out_ptr[base + 1] = v4_buf.y;
        if (rem >= 3) out_ptr[base + 2] = v4_buf.z;
    }

    if (trim_f0) {
        const int32_t start_z = n_out_samples - samples_per_frame;
        for (int32_t k = start_z; k < n_out_samples; ++k) {
            out_ptr[(size_t)k * (size_t)out_sample_stride] = 0.0f;
        }
    }

    if (do_peak_norm && out_peak > 1.0f) {
        const float inv_peak = 1.0f / out_peak;
        const int32_t limit = trim_f0 ? (n_out_samples - samples_per_frame) : n_out_samples;
        for (int32_t k = 0; k < limit; ++k) {
            out_ptr[(size_t)k * (size_t)out_sample_stride] *= inv_peak;
        }
    }

    if (env_peak_out != nullptr) {
        env_peak_out[note_idx] = env_peak_raw / 255.0f;
    }
    if (raw_peak_out != nullptr) {
        raw_peak_out[note_idx] = out_peak;
    }
}

// Generic fused entry point (supports mixed 8580/6581 and AA on/off)
extern "C" __global__ void resid_fp_render_fused_batch(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ env_peak_out,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_render_fused_impl<0, 0>(
        tables_8580, tables_6581,
        frames_ctrl, frames_freq, frames_pw, frames_ad, frames_sr, frames_cut, frames_res, frames_fmode,
        note_flags, ring_mod_ratio, note_n_frames, out_samples, env_peak_out, raw_peak_out,
        batch_size, max_frames, samples_per_frame, n_out_samples, sample_rate, aa_decimation,
        out_note_stride, out_sample_stride
    );
}

// Specialized 8580 4x AA fused kernel (lower register pressure, no 6581 branches)
extern "C" __global__ void resid_fp_render_fused_8580_aa(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ env_peak_out,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_render_fused_impl<1, 1>(
        tables_8580, tables_6581,
        frames_ctrl, frames_freq, frames_pw, frames_ad, frames_sr, frames_cut, frames_res, frames_fmode,
        note_flags, ring_mod_ratio, note_n_frames, out_samples, env_peak_out, raw_peak_out,
        batch_size, max_frames, samples_per_frame, n_out_samples, sample_rate, aa_decimation,
        out_note_stride, out_sample_stride
    );
}

// Specialized 6581 4x AA fused kernel
extern "C" __global__ void resid_fp_render_fused_6581_aa(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ env_peak_out,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_render_fused_impl<2, 1>(
        tables_8580, tables_6581,
        frames_ctrl, frames_freq, frames_pw, frames_ad, frames_sr, frames_cut, frames_res, frames_fmode,
        note_flags, ring_mod_ratio, note_n_frames, out_samples, env_peak_out, raw_peak_out,
        batch_size, max_frames, samples_per_frame, n_out_samples, sample_rate, aa_decimation,
        out_note_stride, out_sample_stride
    );
}

// Specialized 8580 1x fused kernel (O(1) 8580 waveforms + closed-form ExternalFilter ramp)
extern "C" __global__ __launch_bounds__(128, 5) void resid_fp_render_fused_8580_1x(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ env_peak_out,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t /*aa_decimation*/,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_render_fused_impl<1, 2>(
        tables_8580, tables_6581,
        frames_ctrl, frames_freq, frames_pw, frames_ad, frames_sr, frames_cut, frames_res, frames_fmode,
        note_flags, ring_mod_ratio, note_n_frames, out_samples, env_peak_out, raw_peak_out,
        batch_size, max_frames, samples_per_frame, n_out_samples, sample_rate, 0,
        out_note_stride, out_sample_stride
    );
}

// Specialized 6581 1x fused kernel
extern "C" __global__ void resid_fp_render_fused_6581_1x(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ env_peak_out,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t /*aa_decimation*/,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_render_fused_impl<2, 0>(
        tables_8580, tables_6581,
        frames_ctrl, frames_freq, frames_pw, frames_ad, frames_sr, frames_cut, frames_res, frames_fmode,
        note_flags, ring_mod_ratio, note_n_frames, out_samples, env_peak_out, raw_peak_out,
        batch_size, max_frames, samples_per_frame, n_out_samples, sample_rate, 0,
        out_note_stride, out_sample_stride
    );
}

// ============================================================================
// Kernel 2: Dry Pre-Filter Batch Synthesis
// ============================================================================

extern "C" __global__ void resid_fp_render_dry_batch(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const uint8_t* __restrict__ frames_ctrl,
    const uint16_t* __restrict__ frames_freq,
    const uint16_t* __restrict__ frames_pw,
    const uint8_t* __restrict__ frames_ad,
    const uint8_t* __restrict__ frames_sr,
    const uint8_t* __restrict__ note_flags,
    const float* __restrict__ ring_mod_ratio,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ dry_out,
    float* __restrict__ env_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t spf_dry,
    int32_t n_dry_samples,
    uint32_t synth_sr,
    int32_t dry_note_stride,
    int32_t dry_sample_stride
) {
    const int32_t note_idx = (int32_t)(blockIdx.x * blockDim.x + threadIdx.x);
    if (note_idx >= batch_size) {
        return;
    }

    const bool is_6581 = (note_flags[note_idx] & RESID_FLAG_IS_6581) != 0u;
    const ChipTablesGpu* tables = is_6581 ? tables_6581 : tables_8580;

    const int32_t n_frames_raw = (note_n_frames != nullptr) ? note_n_frames[note_idx] : max_frames;
    const int32_t n_frames = (n_frames_raw > 0) ? ((n_frames_raw <= max_frames) ? n_frames_raw : max_frames) : 1;

    const size_t f_base = (size_t)note_idx * (size_t)max_frames;
    const uint8_t* n_ctrl  = frames_ctrl + f_base;
    const uint16_t* n_freq = frames_freq + f_base;
    const uint16_t* n_pw   = frames_pw   + f_base;
    const uint8_t* n_ad    = frames_ad   + f_base;
    const uint8_t* n_sr    = frames_sr   + f_base;

    bool need_mod = false;
    bool has_noise = false;
    for (int32_t f = 0; f < n_frames; ++f) {
        const uint8_t c = n_ctrl[f];
        if ((c & 0x06u) != 0u) need_mod = true;
        if ((c & 0x80u) != 0u) has_noise = true;
    }

    DryVoiceDev voice;
    voice.init(synth_sr, ring_mod_ratio[note_idx], need_mod, has_noise);

    float env_peak_raw = 0.0f;
    float* dst = dry_out + (size_t)note_idx * (size_t)dry_note_stride;

    int32_t idx = 0;
    for (int32_t f = 0; f < n_frames; ++f) {
        voice.write_frame_regs<0>(n_ctrl[f], n_freq[f], n_pw[f], n_ad[f], n_sr[f], tables);
        int32_t n_end = idx + spf_dry;
        if (n_end > n_dry_samples) n_end = n_dry_samples;
        for (int32_t s = idx; s < n_end; ++s) {
            dst[(size_t)s * (size_t)dry_sample_stride] = voice.clock_dry_sample<0, true>(tables, &env_peak_raw);
        }
        idx = n_end;
        if (idx >= n_dry_samples) break;
    }

    if (env_peak_out != nullptr) {
        env_peak_out[note_idx] = env_peak_raw / 255.0f;
    }
}

// ============================================================================
// Kernel 3: Filter + ExternalFilter + 4x AA Grid Fan-Out Kernel
// ============================================================================

template <int CHIP_MODE>
__device__ __forceinline__ void resid_fp_apply_filter_impl(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const float* __restrict__ dry_in,
    const int32_t* __restrict__ dry_indices,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t dry_note_stride,
    int32_t dry_sample_stride,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    __shared__ float s_bw[10];
    const float* bw_coeffs = (aa_decimation != 0)
        ? get_butterworth_4x_coeffs(sample_rate, s_bw)
        : nullptr;

    const int32_t os = (aa_decimation != 0) ? 4 : 1;
    const uint32_t synth_sr = (uint32_t)sample_rate * (uint32_t)os;
    const uint32_t fcyc_den = 10u * synth_sr;
    const uint32_t fcyc_base = 4926242u / fcyc_den;
    const uint32_t fcyc_rem_step = 4926242u % fcyc_den;
    const uint32_t fcyc_lo = (fcyc_base < 1u) ? 1u : fcyc_base;
    const uint32_t fcyc_hi = fcyc_base + 1u;
    const bool fast_23 = (CHIP_MODE == 1) && (fcyc_lo == 2u && fcyc_hi == 3u);

    __shared__ ExtFiltRampCoeffs s_ef_ramp[2];
    if (CHIP_MODE != 2 && !fast_23) {
        if (threadIdx.x == 0) {
            compute_extfilt_ramp_pair(fcyc_lo, fcyc_hi, &s_ef_ramp[0], &s_ef_ramp[1]);
        }
        __syncthreads();
    }

    const int32_t note_idx = (int32_t)(blockIdx.x * blockDim.x + threadIdx.x);
    if (note_idx >= batch_size) {
        return;
    }

    const uint8_t flags = note_flags[note_idx];
    const bool voice_filtered = (flags & RESID_FLAG_VOICE_FILTERED) != 0u;
    const bool is_6581 = (CHIP_MODE == 2) ? true : ((CHIP_MODE == 1) ? false : ((flags & RESID_FLAG_IS_6581) != 0u));
    const bool trim_f0 = (flags & RESID_FLAG_TRIM_TEST_F0) != 0u && (n_out_samples > samples_per_frame);
    const bool do_peak_norm = (flags & RESID_FLAG_PEAK_NORM) != 0u;

    const ChipTablesGpu* tables = is_6581 ? tables_6581 : tables_8580;
    const float voice_dc = (CHIP_MODE == 1) ? 0.0f : __ldg(&tables->voice_dc);

    const int32_t n_frames_raw = (note_n_frames != nullptr) ? note_n_frames[note_idx] : max_frames;
    const int32_t n_frames = (n_frames_raw > 0) ? ((n_frames_raw <= max_frames) ? n_frames_raw : max_frames) : 1;

    const size_t f_base = (size_t)note_idx * (size_t)max_frames;
    const uint8_t* n_cut   = frames_cut   + f_base;
    const uint8_t* n_res   = frames_res   + f_base;
    const uint8_t* n_fmode = frames_fmode + f_base;

    const int32_t dry_buf_idx = (dry_indices != nullptr) ? dry_indices[note_idx] : note_idx;
    const float* dry_ptr = dry_in + (size_t)dry_buf_idx * (size_t)dry_note_stride;
    float* out_ptr = out_samples + (size_t)note_idx * (size_t)out_note_stride;
    const bool use_vec4 = (out_sample_stride == 1 && !trim_f0 && (((uintptr_t)out_ptr & 15u) == 0u));
    float4 v4_buf;

    const int32_t spf_dry = ((samples_per_frame > 1) ? samples_per_frame : 1) * os;
    const int32_t n_dry_samples = n_out_samples * os;

    FilterDev filter;
    filter.init(is_6581);

    ExternalFilterDev extfilt;
    if (!voice_filtered) {
        filter.write_res_filt(0x00u);
        filter.write_mode_vol(0x0Fu);
        float dc_out = filter.settle_dc(voice_dc);
        extfilt.reset_with_dc(dc_out);
    } else {
        filter.fc = 0u;
        filter.write_fc_hi_only(n_cut[0]);
        filter.set_w0();
        const uint8_t vmask0 = ((n_fmode[0] & 0x80u) != 0u && (n_fmode[0] & 0x01u) != 0u) ? 0x01u : 0x00u;
        filter.write_res_filt((uint8_t)((n_res[0] << 4) | vmask0));
        filter.set_q();
        filter.write_mode_vol((uint8_t)((n_fmode[0] & 0x70u) | 0x0Fu));
        float dc_out = filter.settle_dc(voice_dc);
        extfilt.reset_with_dc(dc_out);
    }

    ButterworthStateDev aa_lp;
    aa_lp.reset();

    uint32_t fcyc_rem_acc = 0u;

    float out_peak = 0.0f;

    float dry_curr = (n_dry_samples > 0) ? __ldg(&dry_ptr[0]) : 0.0f;
    for (int32_t f = 0; f < n_frames; ++f) {
        const int32_t i_start = f * spf_dry;
        if (i_start >= n_dry_samples) break;
        const int32_t i_end = ((f + 1 < n_frames) && (i_start + spf_dry < n_dry_samples))
            ? (i_start + spf_dry)
            : n_dry_samples;

        if (f > 0 && voice_filtered) {
            filter.write_fc_hi_only(n_cut[f]);
            const uint8_t vmask = ((n_fmode[f] & 0x80u) != 0u && (n_fmode[f] & 0x01u) != 0u) ? 0x01u : 0x00u;
            filter.write_res_filt((uint8_t)((n_res[f] << 4) | vmask));
            filter.write_mode_vol((uint8_t)((n_fmode[f] & 0x70u) | 0x0Fu));
        }

        for (int32_t i = i_start; i < i_end; ++i) {
            const float dry_next = (i + 1 < n_dry_samples)
                ? __ldg(&dry_ptr[(i + 1) * dry_sample_stride])
                : dry_curr;

            fcyc_rem_acc += fcyc_rem_step;
            uint32_t n_cyc = fcyc_lo;
            if (fcyc_rem_acc >= fcyc_den) {
                fcyc_rem_acc -= fcyc_den;
                n_cyc = fcyc_hi;
            }
            const float inv_nc = (n_cyc < 32u) ? c_inv_u32[n_cyc] : (1.0f / (float)n_cyc);

            const float x0 = dry_curr * RESID_FULL_SCALE + voice_dc;
            const float x1 = dry_next * RESID_FULL_SCALE + voice_dc;
            const float dv = (x1 - x0) * inv_nc;

            float sum;
            if (!voice_filtered && !is_6581) {
                if (fast_23) {
                    extfilt.clock(x0);
                    sum = extfilt.output();
                    extfilt.clock(x0 + dv);
                    sum += extfilt.output();
                    if (n_cyc == 3u) {
                        extfilt.clock(x0 + dv + dv);
                        sum += extfilt.output();
                    }
                } else {
                    sum = extfilt.clock_ramp_n(x0, dv, s_ef_ramp[(n_cyc != fcyc_lo) ? 1 : 0]);
                }
            } else if (fast_23) {
                float fout = filter.clock_v1<CHIP_MODE>(x0);
                extfilt.clock(fout);
                sum = extfilt.output();
                fout = filter.clock_v1<CHIP_MODE>(x0 + dv);
                extfilt.clock(fout);
                sum += extfilt.output();
                if (n_cyc == 3u) {
                    fout = filter.clock_v1<CHIP_MODE>(x0 + dv + dv);
                    extfilt.clock(fout);
                    sum += extfilt.output();
                }
            } else {
                float v = x0;
                sum = 0.0f;
                for (uint32_t c = 0; c < n_cyc; ++c) {
                    const float fout = filter.clock_v1<CHIP_MODE>(v);
                    extfilt.clock(fout);
                    sum += extfilt.output();
                    v += dv;
                }
            }
            const float sample = (sum * inv_nc) * RESID_INV_FULL_SCALE;

            if (aa_decimation != 0) {
                const float y = aa_lp.process(sample, bw_coeffs);
                if ((i & 3) == 3) {
                    const int32_t out_idx = i >> 2;
                    if (out_idx < n_out_samples) {
                        if (use_vec4) {
                            const int32_t lane = out_idx & 3;
                            if (lane == 0) v4_buf.x = y;
                            else if (lane == 1) v4_buf.y = y;
                            else if (lane == 2) v4_buf.z = y;
                            else {
                                v4_buf.w = y;
                                ((float4*)out_ptr)[out_idx >> 2] = v4_buf;
                            }
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        } else if (!trim_f0) {
                            out_ptr[(size_t)out_idx * (size_t)out_sample_stride] = y;
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        } else if (out_idx >= samples_per_frame) {
                            out_ptr[(size_t)(out_idx - samples_per_frame) * (size_t)out_sample_stride] = y;
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        }
                    }
                }
            } else {
                if (!trim_f0) {
                    out_ptr[(size_t)i * (size_t)out_sample_stride] = sample;
                    const float ay = fabsf(sample);
                    if (ay > out_peak) out_peak = ay;
                } else if (i >= samples_per_frame) {
                    out_ptr[(size_t)(i - samples_per_frame) * (size_t)out_sample_stride] = sample;
                    const float ay = fabsf(sample);
                    if (ay > out_peak) out_peak = ay;
                }
            }

            dry_curr = dry_next;
        }
    }

    if (aa_decimation != 0 && use_vec4) {
        const int32_t rem = n_out_samples & 3;
        const int32_t base = n_out_samples & ~3;
        if (rem >= 1) out_ptr[base + 0] = v4_buf.x;
        if (rem >= 2) out_ptr[base + 1] = v4_buf.y;
        if (rem >= 3) out_ptr[base + 2] = v4_buf.z;
    }

    if (trim_f0) {
        const int32_t start_z = n_out_samples - samples_per_frame;
        for (int32_t k = start_z; k < n_out_samples; ++k) {
            out_ptr[(size_t)k * (size_t)out_sample_stride] = 0.0f;
        }
    }

    if (do_peak_norm && out_peak > 1.0f) {
        const float inv_peak = 1.0f / out_peak;
        const int32_t limit = trim_f0 ? (n_out_samples - samples_per_frame) : n_out_samples;
        for (int32_t k = 0; k < limit; ++k) {
            out_ptr[(size_t)k * (size_t)out_sample_stride] *= inv_peak;
        }
    }
    if (raw_peak_out != nullptr) {
        raw_peak_out[note_idx] = out_peak;
    }
}

extern "C" __global__ void resid_fp_apply_filter_batch(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const float* __restrict__ dry_in,
    const int32_t* __restrict__ dry_indices,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t dry_note_stride,
    int32_t dry_sample_stride,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_apply_filter_impl<0>(
        tables_8580, tables_6581, dry_in, dry_indices,
        frames_cut, frames_res, frames_fmode, note_flags, note_n_frames,
        out_samples, raw_peak_out, batch_size, max_frames, samples_per_frame, n_out_samples,
        sample_rate, aa_decimation, dry_note_stride, dry_sample_stride,
        out_note_stride, out_sample_stride
    );
}

extern "C" __global__ void resid_fp_apply_filter_8580(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const float* __restrict__ dry_in,
    const int32_t* __restrict__ dry_indices,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t dry_note_stride,
    int32_t dry_sample_stride,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_apply_filter_impl<1>(
        tables_8580, tables_6581, dry_in, dry_indices,
        frames_cut, frames_res, frames_fmode, note_flags, note_n_frames,
        out_samples, raw_peak_out, batch_size, max_frames, samples_per_frame, n_out_samples,
        sample_rate, aa_decimation, dry_note_stride, dry_sample_stride,
        out_note_stride, out_sample_stride
    );
}

extern "C" __global__ void resid_fp_apply_filter_6581(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const float* __restrict__ dry_in,
    const int32_t* __restrict__ dry_indices,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    const uint8_t* __restrict__ note_flags,
    const int32_t* __restrict__ note_n_frames,
    float* __restrict__ out_samples,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t dry_note_stride,
    int32_t dry_sample_stride,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    resid_fp_apply_filter_impl<2>(
        tables_8580, tables_6581, dry_in, dry_indices,
        frames_cut, frames_res, frames_fmode, note_flags, note_n_frames,
        out_samples, raw_peak_out, batch_size, max_frames, samples_per_frame, n_out_samples,
        sample_rate, aa_decimation, dry_note_stride, dry_sample_stride,
        out_note_stride, out_sample_stride
    );
}

// ============================================================================
// Kernel 4: Shared-Memory 32x32 Tiled Transpose [rows, cols] -> [cols, rows]
// ============================================================================

extern "C" __global__ void resid_fp_transpose_f32(
    const float* __restrict__ src,
    float* __restrict__ dst,
    int32_t rows,
    int32_t cols
) {
    __shared__ float tile[32][33];
    const int32_t x = (int32_t)(blockIdx.x * 32u + threadIdx.x);
    const int32_t y = (int32_t)(blockIdx.y * 32u + threadIdx.y);

    if (x < cols && y < rows) {
        tile[threadIdx.y][threadIdx.x] = src[(size_t)y * (size_t)cols + (size_t)x];
    }
    __syncthreads();

    const int32_t tx = (int32_t)(blockIdx.y * 32u + threadIdx.x);
    const int32_t ty = (int32_t)(blockIdx.x * 32u + threadIdx.y);
    if (tx < rows && ty < cols) {
        dst[(size_t)ty * (size_t)rows + (size_t)tx] = tile[threadIdx.x][threadIdx.y];
    }
}

// ============================================================================
// Kernel 5: Shared Single-SID 2V/3V Filter + ExternalFilter + 4x AA Kernel
// ============================================================================

extern "C" __global__ void resid_fp_shared_filter_batch(
    const ChipTablesGpu* __restrict__ tables_8580,
    const ChipTablesGpu* __restrict__ tables_6581,
    const float* __restrict__ dry_v1,
    const float* __restrict__ dry_v2,
    const float* __restrict__ dry_v3,       // nullable (if null or spec.idx3 < 0 => v3 = 0)
    const SharedFilterJobSpecGpu* __restrict__ specs,
    const uint8_t* __restrict__ frames_cut,
    const uint8_t* __restrict__ frames_res,
    const uint8_t* __restrict__ frames_fmode,
    float* __restrict__ out_samples,
    float* __restrict__ raw_peak_out,
    int32_t batch_size,
    int32_t max_frames,
    int32_t samples_per_frame,
    int32_t n_out_samples,
    uint32_t sample_rate,
    int32_t aa_decimation,
    int32_t dry_note_stride,
    int32_t dry_sample_stride,
    int32_t out_note_stride,
    int32_t out_sample_stride
) {
    __shared__ float s_bw[10];
    const float* bw_coeffs = (aa_decimation != 0)
        ? get_butterworth_4x_coeffs(sample_rate, s_bw)
        : nullptr;

    const int32_t os = (aa_decimation != 0) ? 4 : 1;
    const uint32_t synth_sr = (uint32_t)sample_rate * (uint32_t)os;
    const uint32_t fcyc_den = 10u * synth_sr;
    const uint32_t fcyc_base = 4926242u / fcyc_den;
    const uint32_t fcyc_rem_step = 4926242u % fcyc_den;
    const uint32_t fcyc_lo = (fcyc_base < 1u) ? 1u : fcyc_base;
    const uint32_t fcyc_hi = fcyc_base + 1u;

    __shared__ ExtFiltRampCoeffs s_ef_ramp[2];
    if (threadIdx.x == 0) {
        compute_extfilt_ramp_pair(fcyc_lo, fcyc_hi, &s_ef_ramp[0], &s_ef_ramp[1]);
    }
    __syncthreads();

    const int32_t note_idx = (int32_t)(blockIdx.x * blockDim.x + threadIdx.x);
    if (note_idx >= batch_size) {
        return;
    }

    const SharedFilterJobSpecGpu sp = specs[note_idx];
    const uint8_t vmask_active = (uint8_t)((sp.flags >> 4) & 0x07u);
    const bool has_filter = ((sp.flags & 0x01u) != 0u) && (vmask_active != 0u);
    const bool is_6581 = (sp.flags & 0x02u) != 0u;
    const bool trim_f0 = ((sp.flags & 0x04u) != 0u) && (n_out_samples > samples_per_frame);
    const bool do_peak_norm = (sp.flags & 0x08u) != 0u;

    const ChipTablesGpu* tables = is_6581 ? tables_6581 : tables_8580;
    const float voice_dc = is_6581 ? __ldg(&tables->voice_dc) : 0.0f;

    const int32_t n_frames = (sp.n_frames > 0) ? ((sp.n_frames <= max_frames) ? sp.n_frames : max_frames) : 1;
    const size_t f_base = (size_t)note_idx * (size_t)max_frames;
    const uint8_t* n_cut   = frames_cut   + f_base;
    const uint8_t* n_res   = frames_res   + f_base;
    const uint8_t* n_fmode = frames_fmode + f_base;

    const float* p1 = dry_v1 + (size_t)sp.idx1 * (size_t)dry_note_stride;
    const float* p2 = dry_v2 + (size_t)sp.idx2 * (size_t)dry_note_stride;
    const bool has_v3 = (dry_v3 != nullptr && sp.idx3 >= 0);
    const float* p3 = has_v3 ? (dry_v3 + (size_t)sp.idx3 * (size_t)dry_note_stride) : nullptr;
    const float g1 = sp.gain1 * RESID_FULL_SCALE;
    const float g2 = sp.gain2 * RESID_FULL_SCALE;
    const float g3 = has_v3 ? (sp.gain3 * RESID_FULL_SCALE) : 0.0f;

    float* out_ptr = out_samples + (size_t)note_idx * (size_t)out_note_stride;
    const bool use_vec4 = (out_sample_stride == 1 && !trim_f0 && (((uintptr_t)out_ptr & 15u) == 0u));
    float4 v4_buf;

    const int32_t spf_dry = ((samples_per_frame > 1) ? samples_per_frame : 1) * os;
    const int32_t n_dry_samples = n_out_samples * os;

    FilterDev filter;
    filter.init(is_6581);

    ExternalFilterDev extfilt;
    if (!has_filter) {
        filter.write_res_filt(0x00u);
        filter.write_mode_vol(0x0Fu);
        float dc_out = filter.settle_dc(voice_dc);
        extfilt.reset_with_dc(dc_out);
    } else {
        filter.fc = 0u;
        filter.write_fc_hi_only(n_cut[0]);
        filter.set_w0();
        const uint8_t vmask0 = (n_fmode[0] & 0x80u) ? vmask_active : 0x00u;
        filter.write_res_filt((uint8_t)((n_res[0] << 4) | vmask0));
        filter.set_q();
        filter.write_mode_vol((uint8_t)((n_fmode[0] & 0x70u) | 0x0Fu));
        float dc_out = filter.settle_dc(voice_dc);
        extfilt.reset_with_dc(dc_out);
    }

    ButterworthStateDev aa_lp;
    aa_lp.reset();

    uint32_t fcyc_rem_acc = 0u;

    float out_peak = 0.0f;

    float c1 = (n_dry_samples > 0) ? __ldg(&p1[0]) : 0.0f;
    float c2 = (n_dry_samples > 0) ? __ldg(&p2[0]) : 0.0f;
    float c3 = (has_v3 && n_dry_samples > 0) ? __ldg(&p3[0]) : 0.0f;

    for (int32_t f = 0; f < n_frames; ++f) {
        const int32_t i_start = f * spf_dry;
        if (i_start >= n_dry_samples) break;
        const int32_t i_end = ((f + 1 < n_frames) && (i_start + spf_dry < n_dry_samples))
            ? (i_start + spf_dry)
            : n_dry_samples;

        if (f > 0 && has_filter) {
            filter.write_fc_hi_only(n_cut[f]);
            const uint8_t vmask = (n_fmode[f] & 0x80u) ? vmask_active : 0x00u;
            filter.write_res_filt((uint8_t)((n_res[f] << 4) | vmask));
            filter.write_mode_vol((uint8_t)((n_fmode[f] & 0x70u) | 0x0Fu));
        }

        for (int32_t i = i_start; i < i_end; ++i) {
            const float n1 = (i + 1 < n_dry_samples) ? __ldg(&p1[(i + 1) * dry_sample_stride]) : c1;
            const float n2 = (i + 1 < n_dry_samples) ? __ldg(&p2[(i + 1) * dry_sample_stride]) : c2;
            const float n3 = (has_v3 && i + 1 < n_dry_samples) ? __ldg(&p3[(i + 1) * dry_sample_stride]) : c3;

            fcyc_rem_acc += fcyc_rem_step;
            uint32_t n_cyc = fcyc_lo;
            if (fcyc_rem_acc >= fcyc_den) {
                fcyc_rem_acc -= fcyc_den;
                n_cyc = fcyc_hi;
            }
            const float inv_nc = (n_cyc < 32u) ? c_inv_u32[n_cyc] : (1.0f / (float)n_cyc);

            const float x0_1 = c1 * g1 + voice_dc;
            const float x1_1 = n1 * g1 + voice_dc;
            const float dv1 = (x1_1 - x0_1) * inv_nc;
            const float x0_2 = c2 * g2;
            const float x1_2 = n2 * g2;
            const float dv2 = (x1_2 - x0_2) * inv_nc;
            const float x0_3 = has_v3 ? (c3 * g3) : 0.0f;
            const float x1_3 = has_v3 ? (n3 * g3) : 0.0f;
            const float dv3 = (x1_3 - x0_3) * inv_nc;

            float sum = 0.0f;
            if (!has_filter && !is_6581) {
                sum = extfilt.clock_ramp_n(x0_1 + x0_2 + x0_3, dv1 + dv2 + dv3, s_ef_ramp[(n_cyc != fcyc_lo) ? 1 : 0]);
            } else {
                float v1 = x0_1, v2 = x0_2, v3 = x0_3;
                for (uint32_t c = 0; c < n_cyc; ++c) {
                    const float fout = filter.clock_3v<0>(v1, v2, v3);
                    extfilt.clock(fout);
                    sum += extfilt.output();
                    v1 += dv1;
                    v2 += dv2;
                    v3 += dv3;
                }
            }
            const float sample = (sum * inv_nc) * RESID_INV_FULL_SCALE;

            if (aa_decimation != 0) {
                const float y = aa_lp.process(sample, bw_coeffs);
                if ((i & 3) == 3) {
                    const int32_t out_idx = i >> 2;
                    if (out_idx < n_out_samples) {
                        if (use_vec4) {
                            const int32_t lane = out_idx & 3;
                            if (lane == 0) v4_buf.x = y;
                            else if (lane == 1) v4_buf.y = y;
                            else if (lane == 2) v4_buf.z = y;
                            else {
                                v4_buf.w = y;
                                ((float4*)out_ptr)[out_idx >> 2] = v4_buf;
                            }
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        } else if (!trim_f0) {
                            out_ptr[(size_t)out_idx * (size_t)out_sample_stride] = y;
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        } else if (out_idx >= samples_per_frame) {
                            out_ptr[(size_t)(out_idx - samples_per_frame) * (size_t)out_sample_stride] = y;
                            const float ay = fabsf(y);
                            if (ay > out_peak) out_peak = ay;
                        }
                    }
                }
            } else {
                if (!trim_f0) {
                    out_ptr[(size_t)i * (size_t)out_sample_stride] = sample;
                    const float ay = fabsf(sample);
                    if (ay > out_peak) out_peak = ay;
                } else if (i >= samples_per_frame) {
                    out_ptr[(size_t)(i - samples_per_frame) * (size_t)out_sample_stride] = sample;
                    const float ay = fabsf(sample);
                    if (ay > out_peak) out_peak = ay;
                }
            }

            c1 = n1;
            c2 = n2;
            c3 = n3;
        }
    }

    if (aa_decimation != 0 && use_vec4) {
        const int32_t rem = n_out_samples & 3;
        const int32_t base = n_out_samples & ~3;
        if (rem >= 1) out_ptr[base + 0] = v4_buf.x;
        if (rem >= 2) out_ptr[base + 1] = v4_buf.y;
        if (rem >= 3) out_ptr[base + 2] = v4_buf.z;
    }

    if (trim_f0) {
        const int32_t start_z = n_out_samples - samples_per_frame;
        for (int32_t k = start_z; k < n_out_samples; ++k) {
            out_ptr[(size_t)k * (size_t)out_sample_stride] = 0.0f;
        }
    }

    if (do_peak_norm && out_peak > 1.0f) {
        const float inv_peak = 1.0f / out_peak;
        const int32_t limit = trim_f0 ? (n_out_samples - samples_per_frame) : n_out_samples;
        for (int32_t k = 0; k < limit; ++k) {
            out_ptr[(size_t)k * (size_t)out_sample_stride] *= inv_peak;
        }
    }
    if (raw_peak_out != nullptr) {
        raw_peak_out[note_idx] = out_peak;
    }
}

#include "resid_fp_loss.cu"
