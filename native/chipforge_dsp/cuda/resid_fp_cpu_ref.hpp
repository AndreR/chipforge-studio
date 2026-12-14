#pragma once

#include "resid_fp_types.h"
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <fstream>
#include <stdexcept>
#include <string>
#include <vector>

namespace resid_cpu_ref {

static constexpr int32_t RATE_COUNTER_PERIOD[16] = {
    9, 32, 63, 95, 149, 220, 267, 313,
    392, 977, 1954, 3126, 3907, 11720, 19532, 31251
};

static constexpr uint8_t SUSTAIN_LEVEL[16] = {
    0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
    0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF
};

static constexpr WaveformConfigGpu WFCONFIG[2][5] = {
    {
        // MOS 6581 (kevtris chip G)
        { 0.880815f,  0.0f,       0.0f,       0.3279614f,  0.5999545f },
        { 0.8924618f, 2.014781f,  1.003332f,  0.02992322f, 0.0f },
        { 0.8646501f, 1.712586f,  1.137704f,  0.02845423f, 0.0f },
        { 0.9527834f, 1.794777f,  0.0f,       0.09806272f, 0.7752482f },
        { 0.5f,       0.0f,       1.0f,       0.0f,        0.0f },
    },
    {
        // MOS 8580 (kevtris chip V)
        { 0.9781665f, 0.0f,       0.9899469f, 8.087667f,   0.8226412f },
        { 0.9097769f, 2.039997f,  0.9584096f, 0.1765447f,  0.0f },
        { 0.9231212f, 2.084788f,  0.9493895f, 0.1712518f,  0.0f },
        { 0.9845552f, 1.415612f,  0.9703883f, 3.68829f,    0.8265008f },
        { 0.5f,       0.0f,       1.0f,       0.0f,        0.0f },
    }
};

inline float kinked_dac(uint32_t x, float nonlinearity, uint32_t max_bits) {
    float value = 0.0f;
    uint32_t bit = 1u;
    float weight = 1.0f;
    float dir = 2.0f * nonlinearity;
    for (uint32_t i = 0; i < max_bits; ++i) {
        if ((x & bit) != 0u) {
            value += weight;
        }
        bit <<= 1;
        weight *= dir;
    }
    return value / (weight / nonlinearity / nonlinearity) * (float)(1u << max_bits);
}

inline void populate_bits(uint32_t v, float o[12]) {
    uint32_t j = 1u;
    for (int i = 0; i < 12; ++i) {
        o[i] = (v & j) != 0u ? 1.0f : 0.0f;
        j <<= 1;
    }
}

inline float make_dac_sample(const float o[12], const float dac[12]) {
    float out = 0.0f;
    for (int i = 0; i < 12; ++i) {
        out += o[i] * dac[i];
    }
    return out;
}

inline void calc_waveform_sample(bool is_6581, uint8_t waveform, uint32_t accumulator, uint32_t pw, float o[12]) {
    if (waveform == 4) {
        populate_bits((accumulator >> 12) >= pw ? 0xFFFu : 0x000u, o);
        return;
    }
    int chip_idx = is_6581 ? 0 : 1;
    int cfg_idx = 4;
    if (waveform == 3) cfg_idx = 0;
    else if (waveform == 5) cfg_idx = 1;
    else if (waveform == 6) cfg_idx = 2;
    else if (waveform == 7) cfg_idx = 3;
    const WaveformConfigGpu& config = WFCONFIG[chip_idx][cfg_idx];

    populate_bits(accumulator >> 12, o);

    if ((waveform & 3) == 1) {
        bool top = (accumulator & 0x800000u) != 0u;
        for (int i = 11; i >= 1; --i) {
            o[i] = top ? (1.0f - o[i - 1]) : o[i - 1];
        }
        o[0] = 0.0f;
    }
    if ((waveform & 3) == 3) {
        o[0] *= config.stmix;
        for (int i = 1; i < 12; ++i) {
            o[i] = o[i - 1] * (1.0f - config.stmix) + o[i] * config.stmix;
        }
    }
    o[11] *= config.topbit;

    if (waveform == 3 || waveform > 4) {
        float distancetable[25];
        for (int i = 0; i <= 12; ++i) {
            float d = 1.0f / (1.0f + (float)(i * i) * config.distance);
            distancetable[12 + i] = d;
            distancetable[12 - i] = d;
        }
        float pulse = ((accumulator >> 12) >= pw) ? 1.0f : -1.0f;
        pulse *= config.pulsestrength;

        float tmp[12];
        for (int i = 0; i < 12; ++i) {
            float avg = 0.0f;
            float n = 0.0f;
            for (int j = 0; j < 12; ++j) {
                float weight = distancetable[i - j + 12];
                avg += o[j] * weight;
                n += weight;
            }
            if (waveform > 4) {
                float weight = distancetable[i];
                avg += pulse * weight;
                n += weight;
            }
            tmp[i] = (o[i] + avg / n) * 0.5f;
        }
        std::memcpy(o, tmp, sizeof(tmp));
    }

    const float SHARPNESS = 512.0f;
    for (int i = 0; i < 12; ++i) {
        float v = (o[i] - config.bias) * SHARPNESS + 0.5f;
        o[i] = std::min(std::max(v, 0.0f), 1.0f);
    }
}

inline std::vector<uint8_t> load_wavetables_bin(const std::string& path_hint = "") {
    std::vector<std::string> candidates;
    if (!path_hint.empty()) candidates.push_back(path_hint);
    candidates.push_back("assets/resid_wavetables.bin");
    candidates.push_back("../assets/resid_wavetables.bin");
    candidates.push_back("../../assets/resid_wavetables.bin");
    candidates.push_back("P:/GameDev/Dev/ChipForgeStudio/native/chipforge_dsp/assets/resid_wavetables.bin");

    for (const auto& p : candidates) {
        std::ifstream f(p, std::ios::binary | std::ios::ate);
        if (f.is_open()) {
            size_t sz = (size_t)f.tellg();
            if (sz >= 8 * 4096) {
                f.seekg(0);
                std::vector<uint8_t> data(sz);
                f.read(reinterpret_cast<char*>(data.data()), (std::streamsize)sz);
                return data;
            }
        }
    }
    throw std::runtime_error("Could not locate assets/resid_wavetables.bin");
}

inline void build_chip_tables(bool is_6581, const std::vector<uint8_t>& raw, ChipTablesGpu& out) {
    out.is_6581 = is_6581 ? 1 : 0;
    out.nonlinearity = is_6581 ? RESID_GT2_VOICE_NONLINEARITY_6581 : RESID_GT2_VOICE_NONLINEARITY_8580;
    out.wave_zero = is_6581 ? -896.0f : -2048.0f;
    out.voice_dc = is_6581 ? (float)(0x800 * 0xFF) : 0.0f;

    for (int i = 0; i < 12; ++i) {
        out.dac[i] = kinked_dac(1u << i, out.nonlinearity, 12);
    }
    for (int i = 0; i < 256; ++i) {
        out.env_dac[i] = kinked_dac((uint32_t)i, out.nonlinearity, 8);
    }

    std::memset(out.wftable, 0, sizeof(out.wftable));
    float o[12];
    for (uint8_t waveform = 1; waveform < 8; ++waveform) {
        for (uint32_t phase = 0; phase < 4096; ++phase) {
            uint32_t acc = phase << 12;
            calc_waveform_sample(is_6581, waveform, acc, 0x1000, o);
            out.wftable[(waveform - 1) * 4096 + phase] = make_dac_sample(o, out.dac) + out.wave_zero;
            if (waveform >= 4) {
                calc_waveform_sample(is_6581, waveform, acc, 0x0000, o);
                out.wftable[(waveform + 3) * 4096 + phase] = make_dac_sample(o, out.dac) + out.wave_zero;
            }
        }
    }

    if (raw.size() >= 8 * 4096) {
        size_t base_off = is_6581 ? (4 * 4096) : 0;
        const uint8_t* lut_pt  = raw.data() + base_off;
        const uint8_t* lut_ps  = raw.data() + base_off + 4096;
        const uint8_t* lut_st  = raw.data() + base_off + 2 * 4096;
        const uint8_t* lut_pst = raw.data() + base_off + 3 * 4096;

        auto to_dac = [&](uint8_t b) -> float {
            uint32_t v12 = ((uint32_t)b) << 4;
            float acc = 0.0f;
            for (int bit = 4; bit < 12; ++bit) {
                if ((v12 & (1u << bit)) != 0u) {
                    acc += out.dac[bit];
                }
            }
            return acc + out.wave_zero;
        };

        for (size_t phase = 0; phase < 4096; ++phase) {
            out.wftable[2 * 4096 + phase] = to_dac(lut_st[phase]);
            out.wftable[4 * 4096 + phase] = out.wave_zero;
            out.wftable[5 * 4096 + phase] = out.wave_zero;
            out.wftable[6 * 4096 + phase] = out.wave_zero;
            out.wftable[8 * 4096 + phase] = to_dac(lut_pt[phase]);
            out.wftable[9 * 4096 + phase] = to_dac(lut_ps[phase]);
            out.wftable[10 * 4096 + phase] = to_dac(lut_pst[phase]);
        }
    }
}

// ============================================================================
// Exact CPU Reference Synthesizer (for Parity & CPU Baseline Benchmarking)
// ============================================================================

inline float fastexp(float val) {
    float v = std::min(std::max(val, -80.0f), 80.0f);
    const float A = (float)(1u << 23) / 0.6931471805599453f;
    const float B_MINUS_C = (float)(1u << 23) * 127.0f - 60801.48f * 8.0f + 0.5f;
    int32_t i = (int32_t)(A * v + B_MINUS_C);
    float f;
    std::memcpy(&f, &i, 4);
    return f;
}

struct EnvCpu {
    const ChipTablesGpu* tables;
    int32_t rate_counter = 0;
    int32_t rate_period = 9;
    uint8_t exponential_counter = 0;
    uint8_t exponential_counter_period = 1;
    uint8_t envelope_counter = 0;
    float envelope_counter_dac = 0.0f;
    bool hold_zero = true;
    uint8_t attack = 0, decay = 0, sustain = 0, release = 0, gate = 0;
    uint8_t state = 2;

    void init(const ChipTablesGpu* t) { tables = t; }

    void update_rate_period(int32_t new_period) {
        rate_period = new_period;
        if (rate_period - rate_counter > 0x7FFF) rate_counter += 0x7FFF;
        if (rate_period <= rate_counter) rate_counter -= 0x7FFF;
    }

    void write_control_reg(uint8_t control) {
        uint8_t gate_next = control & 0x01;
        if (gate == 0 && gate_next != 0) {
            state = 0;
            update_rate_period(RATE_COUNTER_PERIOD[attack]);
            hold_zero = false;
        } else if (gate != 0 && gate_next == 0) {
            state = 2;
            update_rate_period(RATE_COUNTER_PERIOD[release]);
        }
        gate = gate_next;
    }

    void write_attack_decay(uint8_t ad) {
        attack = (ad >> 4) & 0x0F;
        decay = ad & 0x0F;
        if (state == 0) update_rate_period(RATE_COUNTER_PERIOD[attack]);
        else if (state == 1) update_rate_period(RATE_COUNTER_PERIOD[decay]);
    }

    void write_sustain_release(uint8_t sr) {
        sustain = (sr >> 4) & 0x0F;
        release = sr & 0x0F;
        if (state == 2) update_rate_period(RATE_COUNTER_PERIOD[release]);
    }

    void clock() {
        rate_counter += 1;
        if (rate_counter != rate_period) return;
        rate_counter = 0;
        bool advance = (state == 0) ? true : ((++exponential_counter) == exponential_counter_period);
        if (advance) {
            exponential_counter = 0;
            if (hold_zero) return;
            if (state == 0) {
                envelope_counter = (uint8_t)(envelope_counter + 1);
                if (envelope_counter == 0xFF) {
                    state = 1;
                    update_rate_period(RATE_COUNTER_PERIOD[decay]);
                }
            } else if (state == 1) {
                if (envelope_counter != SUSTAIN_LEVEL[sustain]) {
                    envelope_counter = (uint8_t)(envelope_counter - 1);
                }
            } else {
                envelope_counter = (uint8_t)(envelope_counter - 1);
            }
            switch (envelope_counter) {
                case 0xFF: exponential_counter_period = 1; break;
                case 0x5D: exponential_counter_period = 2; break;
                case 0x36: exponential_counter_period = 4; break;
                case 0x1A: exponential_counter_period = 8; break;
                case 0x0E: exponential_counter_period = 16; break;
                case 0x06: exponential_counter_period = 30; break;
                case 0x00: exponential_counter_period = 1; hold_zero = true; break;
                default: break;
            }
            envelope_counter_dac = tables->env_dac[envelope_counter];
        }
    }
};

struct WaveCpu {
    const ChipTablesGpu* tables;
    uint32_t accumulator = 0;
    uint32_t shift_register = 0x7FFFFCu;
    bool msb_rising = false;
    float previous_dac = 0.0f;
    int32_t noise_overwrite_delay = 0;
    uint16_t freq = 0, pw = 0;
    uint8_t waveform = 0;
    bool test = false, ring_mod = false, sync = false;

    void init(const ChipTablesGpu* t) { tables = t; }

    uint32_t output_n() const {
        uint32_t sr = shift_register;
        return ((sr & 0x400000u) >> 11) | ((sr & 0x100000u) >> 10) | ((sr & 0x010000u) >> 7)
             | ((sr & 0x002000u) >> 5) | ((sr & 0x000800u) >> 4) | ((sr & 0x000080u) >> 1)
             | ((sr & 0x000010u) << 1) | ((sr & 0x000004u) << 2);
    }

    float output(uint32_t sync_source_acc) const {
        if (waveform == 0 || waveform > 7) return previous_dac;
        uint32_t phase = accumulator >> 12;
        uint32_t idx = (waveform >= 4 && (test || phase >= pw)) ? (waveform + 3u) : (waveform - 1u);
        if ((waveform & 3) == 1 && ring_mod && (sync_source_acc & 0x800000u) != 0u) phase ^= 0x800u;
        return tables->wftable[idx * 4096u + phase];
    }

    void clock_noise(bool do_clock) {
        if (do_clock) {
            uint32_t bit0 = ((shift_register >> 22) ^ (shift_register >> 17)) & 1u;
            shift_register = ((shift_register << 1) | bit0) & 0x7FFFFFu;
        }
        if (waveform > 8) {
            shift_register &= 0x7FFFFFu ^ (1u<<22) ^ (1u<<20) ^ (1u<<16) ^ (1u<<13)
                            ^ (1u<<11) ^ (1u<<7) ^ (1u<<4) ^ (1u<<2);
        }
        if (waveform >= 8) {
            uint8_t prev = (uint8_t)(output_n() >> 4);
            float out = tables->wave_zero;
            for (int i = 0; i < 8; ++i) {
                if (prev & (1u << i)) out += tables->dac[i + 4];
            }
            previous_dac = out;
        }
    }

    void write_control_reg(uint32_t sync_source_acc, uint8_t control) {
        uint8_t wn = (control >> 4) & 0x0F;
        if (wn == 0 && waveform >= 1 && waveform <= 7) previous_dac = output(sync_source_acc);
        waveform = wn;
        ring_mod = (control & 0x04) != 0;
        sync = (control & 0x02) != 0;
        bool tn = (control & 0x08) != 0;
        if (tn && !test) {
            accumulator = 0;
            uint32_t bit19 = (shift_register >> 18) & 2u;
            shift_register = (shift_register & 0x7FFFFDu) | (bit19 ^ 2u);
            noise_overwrite_delay = 200000;
        } else if (!tn) {
            clock_noise(test);
        }
        test = tn;
    }

    void clock() {
        if (test) {
            if (noise_overwrite_delay != 0) {
                --noise_overwrite_delay;
                if (noise_overwrite_delay == 0) {
                    shift_register |= 0x7FFFFCu;
                    clock_noise(false);
                }
            }
            msb_rising = false;
            return;
        }
        uint32_t acc_prev = accumulator;
        accumulator = (accumulator + freq) & 0xFFFFFFu;
        msb_rising = ((acc_prev & 0x800000u) == 0u) && ((accumulator & 0x800000u) != 0u);
        if ((acc_prev & 0x080000u) == 0u && (accumulator & 0x080000u) != 0u) clock_noise(true);
    }
};

struct FilterCpu {
    bool is_6581;
    uint16_t fc = 0;
    uint8_t res = 0, filt = 0, hp_bp_lp = 0;
    float volf = 1.0f;
    float clock_frequency;
    float attenuation = 0.50f;
    float distortion_nonlinearity = 3.3e6f;
    float intermixing_leaks = 1.0e-4f;
    float type3_baseresistance = 1147036.4394268463f;
    float type3_offset = 274228796.97550374f;
    float type3_steepness;
    float type3_minimumfetresistance = 16125.154840564108f;
    float type4_k = 5.5f, type4_b = 20.0f;
    float vhp = 0.0f, vbp = 0.0f, vlp = 0.0f;
    float type4_w0_cache = 0.0f, inv_q = 1.0f, type3_fc_kink_exp = 0.0f, distortion_ct, nonlinearity;

    FilterCpu(bool chip6581, float fclk) : is_6581(chip6581), clock_frequency(fclk) {
        type3_steepness = -std::log(1.0066634233403395f) / RESID_FC_TO_OSC;
        distortion_ct = 1.0f / (RESID_SIDCAPS_6581 * fclk);
        nonlinearity = chip6581 ? RESID_GT2_VOICE_NONLINEARITY_6581 : RESID_GT2_VOICE_NONLINEARITY_8580;
        set_w0();
        set_q();
    }

    void set_w0() {
        if (is_6581) {
            float k = kinked_dac(fc, nonlinearity, 11);
            type3_fc_kink_exp = type3_offset * std::exp(k * type3_steepness * RESID_FC_TO_OSC);
        } else {
            float freq = type4_k * (float)fc + type4_b;
            type4_w0_cache = 2.0f * 3.14159265358979323846f * freq / clock_frequency;
        }
    }

    void set_q() {
        inv_q = is_6581 ? (1.0f / (0.5f + (float)res / 20.0f)) : (1.0f / (0.707f + (float)res / 15.0f));
    }

    void write_fc_lo(uint8_t lo) { fc = (fc & 0x7F8u) | (lo & 0x07u); set_w0(); }
    void write_fc_hi(uint8_t hi) { fc = (((uint16_t)hi << 3) & 0x7F8u) | (fc & 0x07u); set_w0(); }
    void write_res_filt(uint8_t rf) { res = (rf >> 4) & 0x0F; set_q(); filt = rf & 0x0F; }
    void write_mode_vol(uint8_t mv) { hp_bp_lp = (mv >> 4) & 0x07; volf = (float)(mv & 0x0F) / 15.0f; }

    float type3_w0(float dist) const {
        float fet = type3_fc_kink_exp;
        if (dist > 0.0f) fet *= fastexp(dist * type3_steepness);
        float dyn_r = type3_minimumfetresistance + fet;
        return distortion_ct * ((type3_baseresistance + dyn_r) / (type3_baseresistance * dyn_r));
    }

    float waveshaper1(float v) const {
        if (v > distortion_nonlinearity) v -= (v - distortion_nonlinearity) * 0.5f;
        return v;
    }

    float settle_dc(float voice1_dc) {
        if (filt & 1) {
            vbp = 0.0f; vhp = 0.0f;
            vlp = is_6581 ? (-voice1_dc * 0.85f) : (-voice1_dc);
            float vf = (hp_bp_lp & 1) ? vlp : 0.0f;
            vf *= volf;
            if (is_6581) vf = waveshaper1(vf);
            return vf;
        } else {
            vbp = 0.0f; vhp = 0.0f; vlp = 0.0f;
            float vf = voice1_dc * volf;
            if (is_6581) vf = waveshaper1(vf);
            return vf;
        }
    }

    float clock(float voice1) {
        float vi = (filt & 1) ? voice1 : 0.0f;
        float vf = (filt & 1) ? 0.0f : voice1;
        if (hp_bp_lp & 1) vf += vlp;
        if (hp_bp_lp & 2) vf += vbp;
        if (hp_bp_lp & 4) vf += vhp;
        if (is_6581) {
            vlp -= vbp * type3_w0(vbp);
            vbp -= vhp * type3_w0(vhp);
            vhp = (vbp * inv_q - vlp - vi * 0.85f) * attenuation;
            if (hp_bp_lp & 1) vlp += vf * intermixing_leaks;
            if (hp_bp_lp & 2) vbp += vf * intermixing_leaks;
            if (hp_bp_lp & 4) vhp += vf * intermixing_leaks;
            vf *= volf;
            vf = waveshaper1(vf);
        } else {
            vlp += vbp * type4_w0_cache;
            vbp += vhp * type4_w0_cache;
            vhp = -vbp * inv_q - vlp - vi;
            vf *= volf;
        }
        return vf;
    }
};

struct ExtFilterCpu {
    float vlp = 0.0f, vhp = 0.0f, w0lp, w0hp;
    explicit ExtFilterCpu(float fclk) {
        w0hp = 100.0f / fclk;
        w0lp = RESID_EXT_PASS_FREQ * 2.0f * 3.14159265358979323846f / fclk;
    }
    void reset_with_dc(float dc) { vlp = dc; vhp = dc; }
    void clock(float vi) {
        float dvlp = w0lp * (vi - vlp);
        float dvhp = w0hp * (vlp - vhp);
        vlp += dvlp; vhp += dvhp;
    }
    float output() const { return vlp - vhp; }
};

struct BiquadCpu {
    float b0, b1, b2, a1, a2, z1 = 0.0f, z2 = 0.0f;
    static BiquadCpu lowpass(double fc_hz, double fs_hz, double q) {
        double w0 = 2.0 * 3.14159265358979323846 * fc_hz / fs_hz;
        double cos_w0 = std::cos(w0), sin_w0 = std::sin(w0);
        double alpha = sin_w0 / (2.0 * q);
        double a0 = 1.0 + alpha;
        return {
            (float)(((1.0 - cos_w0) * 0.5) / a0),
            (float)((1.0 - cos_w0) / a0),
            (float)(((1.0 - cos_w0) * 0.5) / a0),
            (float)((-2.0 * cos_w0) / a0),
            (float)((1.0 - alpha) / a0),
            0.0f, 0.0f
        };
    }
    float process(float x) {
        float y = b0 * x + z1;
        z1 = b1 * x - a1 * y + z2;
        z2 = b2 * x - a2 * y;
        return y;
    }
};

struct ButterworthLp4Cpu {
    BiquadCpu s1, s2;
    static ButterworthLp4Cpu for_decimation_4x(uint32_t target_sr) {
        double sr = std::max(target_sr, 8000u);
        double fs = 4.0 * sr;
        double fc = std::min(std::max(std::min(0.43 * sr, 18500.0), 20.0), fs * 0.48);
        return { BiquadCpu::lowpass(fc, fs, 0.54119610), BiquadCpu::lowpass(fc, fs, 1.30656296) };
    }
    float process(float x) { return s2.process(s1.process(x)); }
};

inline std::vector<float> cpu_synthesize_note_ref(
    const ChipTablesGpu& tables,
    const uint8_t* frame_ctrl,
    const uint16_t* frame_freq,
    const uint16_t* frame_pw,
    const uint8_t* frame_ad,
    const uint8_t* frame_sr,
    const uint8_t* frame_cut,
    const uint8_t* frame_res,
    const uint8_t* frame_fmode,
    int n_frames,
    int samples_per_frame,
    int n_out_samples,
    uint32_t sample_rate,
    float ring_mod_ratio,
    bool voice_is_filtered,
    bool aa_decimation,
    bool trim_test_f0 = false,
    bool peak_norm = false,
    float* env_peak_out = nullptr
) {
    const int os = aa_decimation ? 4 : 1;
    const uint32_t synth_sr = sample_rate * (uint32_t)os;
    const int spf_dry = samples_per_frame * os;
    const int n_dry = n_out_samples * os;

    WaveCpu wave, mod_wave;
    EnvCpu env;
    wave.init(&tables);
    mod_wave.init(&tables);
    env.init(&tables);

    bool need_mod = false;
    for (int f = 0; f < n_frames; ++f) {
        if ((frame_ctrl[f] & 0x06) != 0) { need_mod = true; break; }
    }
    double rm_ratio = (ring_mod_ratio > 0.01f) ? (double)ring_mod_ratio : 1.0;
    double cyc_accum = 0.0;
    double cyc_step = RESID_PAL_CLOCK_HZ / (double)synth_sr;

    std::vector<float> dry_out(n_dry);
    float env_peak = 0.0f;
    int idx = 0;
    for (int f = 0; f < n_frames; ++f) {
        uint8_t ctrl = frame_ctrl[f];
        uint16_t freq = frame_freq[f];
        uint16_t pw = frame_pw[f] & 0x0FFE;
        env.write_attack_decay(frame_ad[f]);
        env.write_sustain_release(frame_sr[f]);
        wave.pw = pw & 0x0FFF;
        if ((ctrl & 0x02) != 0) {
            uint16_t cf = (uint16_t)std::min(std::max(std::round((double)freq * rm_ratio), 1.0), 65535.0);
            wave.freq = cf;
            mod_wave.freq = freq;
        } else {
            wave.freq = freq;
            if (need_mod) {
                uint16_t mf = (uint16_t)std::min(std::max(std::round((double)freq * rm_ratio), 1.0), 65535.0);
                mod_wave.freq = mf;
            }
        }
        wave.write_control_reg(mod_wave.accumulator, ctrl);
        env.write_control_reg(ctrl);

        int n_end = std::min(idx + spf_dry, n_dry);
        for (int s = idx; s < n_end; ++s) {
            cyc_accum += cyc_step;
            uint32_t n_cyc = (uint32_t)cyc_accum;
            cyc_accum -= (double)n_cyc;
            float acc = 0.0f;
            for (uint32_t c = 0; c < n_cyc; ++c) {
                env.clock();
                wave.clock();
                if (need_mod) {
                    mod_wave.clock();
                    if (mod_wave.msb_rising && wave.sync) wave.accumulator = 0;
                }
                float e = env.envelope_counter_dac;
                if (e > env_peak) env_peak = e;
                acc += wave.output(mod_wave.accumulator) * e;
            }
            dry_out[s] = (n_cyc > 0) ? ((acc / (float)n_cyc) * RESID_INV_FULL_SCALE) : 0.0f;
        }
        idx = n_end;
        if (idx >= n_dry) break;
    }
    if (env_peak_out) *env_peak_out = env_peak / 255.0f;

    // Stage 2: FilterCpu + ExtFilterCpu + ButterworthLp4Cpu
    float fclk = (float)(RESID_PAL_CLOCK_HZ * 0.5);
    FilterCpu filter(tables.is_6581 != 0, fclk);
    ExtFilterCpu extfilt(fclk);
    if (!voice_is_filtered) {
        filter.write_res_filt(0x00);
        filter.write_mode_vol(0x0F);
        extfilt.reset_with_dc(filter.settle_dc(tables.voice_dc));
    } else {
        filter.write_fc_lo(0x00);
        filter.write_fc_hi(frame_cut[0]);
        const uint8_t vmask0 = ((frame_fmode[0] & 0x80u) != 0u && (frame_fmode[0] & 0x01u) != 0u) ? 0x01u : 0x00u;
        filter.write_res_filt((uint8_t)((frame_res[0] << 4) | vmask0));
        filter.write_mode_vol((uint8_t)((frame_fmode[0] & 0x70) | 0x0F));
        extfilt.reset_with_dc(filter.settle_dc(tables.voice_dc));
    }

    ButterworthLp4Cpu aa_lp = ButterworthLp4Cpu::for_decimation_4x(sample_rate);
    double filt_cyc_per_sample = (RESID_PAL_CLOCK_HZ * 0.5) / ((double)sample_rate * (double)os);
    double filt_cyc_acc = 0.0;
    std::vector<float> out(n_out_samples, 0.0f);
    int prev_f = voice_is_filtered ? 0 : -1;

    for (int i = 0; i < n_dry; ++i) {
        if (voice_is_filtered) {
            int f = std::min(i / spf_dry, n_frames - 1);
            if (f != prev_f) {
                prev_f = f;
                filter.write_fc_lo(0x00);
                filter.write_fc_hi(frame_cut[f]);
                const uint8_t vmask = ((frame_fmode[f] & 0x80u) != 0u && (frame_fmode[f] & 0x01u) != 0u) ? 0x01u : 0x00u;
                filter.write_res_filt((uint8_t)((frame_res[f] << 4) | vmask));
                filter.write_mode_vol((uint8_t)((frame_fmode[f] & 0x70) | 0x0F));
            }
        }
        filt_cyc_acc += filt_cyc_per_sample;
        uint32_t n_cyc = std::max(1u, (uint32_t)filt_cyc_acc);
        filt_cyc_acc -= (double)n_cyc;
        float x0 = dry_out[i] * RESID_FULL_SCALE + tables.voice_dc;
        float x1 = (i + 1 < n_dry) ? (dry_out[i + 1] * RESID_FULL_SCALE + tables.voice_dc) : x0;
        float inv_nc = 1.0f / (float)n_cyc;
        float sum = 0.0f;
        for (uint32_t c = 0; c < n_cyc; ++c) {
            float t = (float)c * inv_nc;
            float v = x0 + (x1 - x0) * t;
            float fout = filter.clock(v);
            extfilt.clock(fout);
            sum += extfilt.output();
        }
        float sample = (sum * inv_nc) * RESID_INV_FULL_SCALE;
        if (aa_decimation) {
            float y = aa_lp.process(sample);
            if ((i & 3) == 3) {
                int oi = i >> 2;
                if (oi < n_out_samples) out[oi] = y;
            }
        } else {
            out[i] = sample;
        }
    }

    if (trim_test_f0 && n_out_samples > samples_per_frame) {
        for (int k = 0; k < n_out_samples - samples_per_frame; ++k) {
            out[k] = out[k + samples_per_frame];
        }
        for (int k = n_out_samples - samples_per_frame; k < n_out_samples; ++k) {
            out[k] = 0.0f;
        }
    }
    if (peak_norm) {
        float pk = 0.0f;
        for (float v : out) pk = std::max(pk, std::fabs(v));
        if (pk > 1.0f) {
            float inv = 1.0f / pk;
            for (float& v : out) v *= inv;
        }
    }
    return out;
}

} // namespace resid_cpu_ref
