#pragma once

#include "resid_fp_types.h"
#include "resid_fp_twiddles.cuh"
#include <math.h>
#include <stdint.h>

// ============================================================================
// Complex & Math Helpers for Shared-Memory Bluestein FFT & Feature Extraction
// ============================================================================

__device__ __forceinline__ float2 c_make(float x, float y) {
    float2 r;
    r.x = x;
    r.y = y;
    return r;
}

__device__ __forceinline__ float2 c_add(float2 a, float2 b) {
    return c_make(a.x + b.x, a.y + b.y);
}

__device__ __forceinline__ float2 c_sub(float2 a, float2 b) {
    return c_make(a.x - b.x, a.y - b.y);
}

__device__ __forceinline__ float2 c_mul(float2 a, float2 b) {
    return c_make(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
}

__device__ __forceinline__ float warp_reduce_sum(float val) {
    #pragma unroll
    for (int offset = 16; offset > 0; offset >>= 1) {
        val += __shfl_down_sync(0xFFFFFFFFu, val, offset);
    }
    return val;
}

__device__ __forceinline__ float warp_reduce_max(float val) {
    #pragma unroll
    for (int offset = 16; offset > 0; offset >>= 1) {
        val = fmaxf(val, __shfl_down_sync(0xFFFFFFFFu, val, offset));
    }
    return val;
}

__device__ __forceinline__ float block_reduce_sum(float val, float* __restrict__ s_red, int tid, int bdim) {
    val = warp_reduce_sum(val);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[warp] = val;
    }
    __syncthreads();
    if (warp == 0) {
        float v = (lane < n_warps) ? s_red[lane] : 0.0f;
        v = warp_reduce_sum(v);
        if (lane == 0) s_red[32] = v;
    }
    __syncthreads();
    const float res = s_red[32];
    __syncthreads();
    return res;
}

__device__ __forceinline__ float block_reduce_max(float val, float* __restrict__ s_red, int tid, int bdim) {
    val = warp_reduce_max(val);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[warp] = val;
    }
    __syncthreads();
    if (warp == 0) {
        float v = (lane < n_warps) ? s_red[lane] : -3.402823466e+38f;
        v = warp_reduce_max(v);
        if (lane == 0) s_red[32] = v;
    }
    __syncthreads();
    const float res = s_red[32];
    __syncthreads();
    return res;
}

// Batched 6-value block sum reduction (requires bdim <= 256 / n_warps <= 8): 2 __syncthreads() instead of 54!
__device__ __forceinline__ void block_reduce_sum6(
    float v0, float v1, float v2, float v3, float v4, float v5,
    float* __restrict__ s_red, int tid, int bdim,
    float* o0, float* o1, float* o2, float* o3, float* o4, float* o5
) {
    v0 = warp_reduce_sum(v0);
    v1 = warp_reduce_sum(v1);
    v2 = warp_reduce_sum(v2);
    v3 = warp_reduce_sum(v3);
    v4 = warp_reduce_sum(v4);
    v5 = warp_reduce_sum(v5);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5; // <= 8 for bdim <= 256
    if (lane == 0) {
        s_red[0 * 8 + warp] = v0;
        s_red[1 * 8 + warp] = v1;
        s_red[2 * 8 + warp] = v2;
        s_red[3 * 8 + warp] = v3;
        s_red[4 * 8 + warp] = v4;
        s_red[5 * 8 + warp] = v5;
    }
    __syncthreads();
    if (tid < 6) {
        float s = 0.0f;
        for (int w = 0; w < n_warps; ++w) {
            s += s_red[tid * 8 + w];
        }
        s_red[64 + tid] = s;
    }
    __syncthreads();
    *o0 = s_red[64 + 0];
    *o1 = s_red[64 + 1];
    *o2 = s_red[64 + 2];
    *o3 = s_red[64 + 3];
    *o4 = s_red[64 + 4];
    *o5 = s_red[64 + 5];
}

// Batched 2-sum + 1-max block reduction (requires bdim <= 256 / n_warps <= 8): 2 __syncthreads() instead of 6!
__device__ __forceinline__ void block_reduce_sum2_max1(
    float sum0, float sum1, float max0,
    float* __restrict__ s_red, int tid, int bdim,
    float* o_sum0, float* o_sum1, float* o_max0
) {
    sum0 = warp_reduce_sum(sum0);
    sum1 = warp_reduce_sum(sum1);
    max0 = warp_reduce_max(max0);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5; // <= 8 for bdim <= 256
    if (lane == 0) {
        s_red[0 * 8 + warp] = sum0;
        s_red[1 * 8 + warp] = sum1;
        s_red[2 * 8 + warp] = max0;
    }
    __syncthreads();
    if (tid < 3) {
        if (tid < 2) {
            float s = 0.0f;
            for (int w = 0; w < n_warps; ++w) {
                s += s_red[tid * 8 + w];
            }
            s_red[64 + tid] = s;
        } else {
            float mx = -3.402823466e+38f;
            for (int w = 0; w < n_warps; ++w) {
                mx = fmaxf(mx, s_red[2 * 8 + w]);
            }
            s_red[64 + 2] = mx;
        }
    }
    __syncthreads();
    *o_sum0 = s_red[64 + 0];
    *o_sum1 = s_red[64 + 1];
    *o_max0 = s_red[64 + 2];
}

static_assert(
    RESID_FEAT_MAX_M_MAIN <= 4096 && RESID_FEAT_MAX_M_SHORT <= 4096,
    "d_fft_twiddle_4096 supports FFT sizes M <= 4096"
);

// In-place mixed Radix-4 / Radix-2 Cooley-Tukey FFT in shared memory using precomputed twiddle LUT.
// Zero __sincosf() SFU calls, half the stages and __syncthreads() for power-of-4 sizes (4096, 1024, 256).
// dir = +1 for forward (exp(-i*2*pi*k*n/M)), -1 for UNSCALED inverse (exp(+i*2*pi*k*n/M); caller folds 1/M).
__device__ void smem_fft_radix2(float2* __restrict__ buf, int M, int dir, int tid, int bdim) {
    if (M <= 1) return;
    const int log_m = __ffs(M) - 1;
    const int shift = 32 - log_m;
    for (int i = tid; i < M; i += bdim) {
        const int r = (int)(__brev((unsigned int)i) >> shift);
        if (i < r) {
            const float2 tmp = buf[i];
            buf[i] = buf[r];
            buf[r] = tmp;
        }
    }
    __syncthreads();

    int stage = 0;
    int half = 1;

    // If log_m is odd (e.g. 2048, 512), run 1 initial Radix-2 stage (trivial twiddle = 1+0i!)
    if ((log_m & 1) != 0) {
        const int half_m = M >> 1;
        for (int idx = tid; idx < half_m; idx += bdim) {
            const int i0 = idx << 1;
            const int i1 = i0 + 1;
            const float2 u = buf[i0];
            const float2 v = buf[i1];
            buf[i0] = c_add(u, v);
            buf[i1] = c_sub(u, v);
        }
        __syncthreads();
        stage = 1;
        half = 2;
    }

    // Remaining stages are an even count -> fuse pairs into Radix-4 stages!
    const int quarter_m = M >> 2;
    const float dir_f = (dir > 0) ? 1.0f : -1.0f;

    // Fast path for stage == 0 (half == 1): j is always 0 -> all twiddles are 1+0i (zero loads, zero muls!)
    if (half == 1 && half < M) {
        for (int idx = tid; idx < quarter_m; idx += bdim) {
            const int i0 = idx << 2;
            const float2 x0 = buf[i0];
            const float2 x1 = buf[i0 + 1];
            const float2 x2 = buf[i0 + 2];
            const float2 x3 = buf[i0 + 3];
            const float2 t0 = c_add(x0, x1);
            const float2 t1 = c_sub(x0, x1);
            const float2 t2 = c_add(x2, x3);
            const float2 t3 = c_sub(x2, x3);
            const float2 t3_rot = (dir > 0) ? c_make(t3.y, -t3.x) : c_make(-t3.y, t3.x);
            buf[i0]     = c_add(t0, t2);
            buf[i0 + 2] = c_sub(t0, t2);
            buf[i0 + 1] = c_add(t1, t3_rot);
            buf[i0 + 3] = c_sub(t1, t3_rot);
        }
        __syncthreads();
        half = 4;
        stage = 2;
    }

    for (; half < M; half <<= 2, stage += 2) {
        const int step = half << 2;   // 4 * half
        const int mask = half - 1;
        // Twiddle step in 4096-point table for W_{4*half}^j = W_4096^(j * (4096 / (4*half)))
        const int tw_stride = 1024 >> stage; // = 4096 / (4 * half)
        for (int idx = tid; idx < quarter_m; idx += bdim) {
            const int grp = idx >> stage;
            const int j = idx & mask;
            const int i0 = grp * step + j;
            const int i1 = i0 + half;
            const int i2 = i1 + half;
            const int i3 = i2 + half;

            float2 x0 = buf[i0];
            float2 x1 = buf[i1];
            float2 x2 = buf[i2];
            float2 x3 = buf[i3];

            if (j != 0) {
                const int k1 = j * tw_stride;
                const int k2 = k1 << 1;
                const int k3 = k1 + k2;
                const float2 w1_raw = __ldg(&d_fft_twiddle_4096[k1]);
                const float2 w2_raw = __ldg(&d_fft_twiddle_4096[k2]);
                float2 w3_raw;
                if (k3 < 2048) {
                    w3_raw = __ldg(&d_fft_twiddle_4096[k3]);
                } else {
                    const float2 t = __ldg(&d_fft_twiddle_4096[k3 - 2048]);
                    w3_raw = c_make(-t.x, -t.y);
                }
                const float2 w1 = c_make(w1_raw.x, w1_raw.y * dir_f);
                const float2 w2 = c_make(w2_raw.x, w2_raw.y * dir_f);
                const float2 w3 = c_make(w3_raw.x, w3_raw.y * dir_f);
                x1 = c_mul(x1, w2);
                x2 = c_mul(x2, w1);
                x3 = c_mul(x3, w3);
            }

            const float2 t0 = c_add(x0, x1);
            const float2 t1 = c_sub(x0, x1);
            const float2 t2 = c_add(x2, x3);
            const float2 t3 = c_sub(x2, x3);
            const float2 t3_rot = (dir > 0) ? c_make(t3.y, -t3.x) : c_make(-t3.y, t3.x);

            buf[i0] = c_add(t0, t2);
            buf[i2] = c_sub(t0, t2);
            buf[i1] = c_add(t1, t3_rot);
            buf[i3] = c_sub(t1, t3_rot);
        }
        __syncthreads();
    }
}

// Exact port of percentile_active in loss.rs:293-306 (called by thread 0 on small arrays <= 256)
__device__ float dev_percentile_active(
    const float* __restrict__ vals,
    int n,
    int pct_num,
    int pct_den,
    float min_frac_of_max,
    float* __restrict__ tmp
) {
    float max_v = 0.0f;
    for (int i = 0; i < n; ++i) {
        if (vals[i] > max_v) max_v = vals[i];
    }
    if (max_v <= 0.0f) return 0.0f;
    const float thresh = max_v * min_frac_of_max;
    int m = 0;
    for (int i = 0; i < n; ++i) {
        if (vals[i] >= thresh) {
            tmp[m++] = vals[i];
        }
    }
    if (m < 2) return max_v;
    // Insertion sort on <= 256 elements
    for (int i = 1; i < m; ++i) {
        float key = tmp[i];
        int j = i - 1;
        while (j >= 0 && tmp[j] > key) {
            tmp[j + 1] = tmp[j];
            --j;
        }
        tmp[j + 1] = key;
    }
    const int idx = ((m - 1) * pct_num) / pct_den;
    return tmp[idx];
}

// Direct DFT band measurement for measure_vib_bands (loss.rs:866-909), length <= 256
__device__ void dev_measure_vib_bands(
    const float* __restrict__ cents_sl,
    int len,
    float* __restrict__ s_vwork,   // >= 256 floats
    float* __restrict__ s_vp2,     // >= 129 floats
    float* __restrict__ s_red,     // 256 floats
    int tid,
    int bdim,
    float* out_slow,
    float* out_fast,
    float* out_rate
) {
    if (len < 6) {
        *out_slow = 0.0f;
        *out_fast = 0.0f;
        *out_rate = 0.0f;
        return;
    }
    if (tid == 0) {
        float sum_c = 0.0f;
        for (int i = 0; i < len; ++i) sum_c += cents_sl[i];
        const float mean_c = sum_c / (float)len;
        const float denom = (float)(len - 1);
        for (int i = 0; i < len; ++i) {
            const float w = 0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / denom);
            s_vwork[i] = (cents_sl[i] - mean_c) * w;
        }
    }
    __syncthreads();

    const int n_bins = len / 2 + 1;
    if (tid < n_bins) {
        const float angle_base = -2.0f * 3.14159265358979323846f * (float)tid / (float)len;
        float re = 0.0f, im = 0.0f;
        for (int i = 0; i < len; ++i) {
            float s, c;
            __sincosf(angle_base * (float)i, &s, &c);
            const float x = s_vwork[i];
            re += x * c;
            im += x * s;
        }
        s_vp2[tid] = re * re + im * im;
    }
    __syncthreads();

    if (tid == 0) {
        const float c_df = (float)RESID_PAL_FPS / (float)len;
        float sum_slow2 = 0.0f, sum_fast2 = 0.0f, weighted_f = 0.0f, sum_all2 = 0.0f;
        for (int b = 0; b < n_bins; ++b) {
            const float cf = (float)b * c_df;
            const float p2 = s_vp2[b];
            if (cf >= 1.8f && cf <= 9.0f) {
                sum_slow2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            } else if (cf > 9.0f && cf <= 24.0f) {
                sum_fast2 += p2;
                weighted_f += cf * p2;
                sum_all2 += p2;
            }
        }
        const float norm_d = fmaxf((float)len * 0.612f, 1.0f);
        const float slow_c = fminf(sqrtf(sum_slow2 * 2.0f) / norm_d, 60.0f);
        const float fast_c = fminf(sqrtf(sum_fast2 * 2.0f) / norm_d, 60.0f);
        const float tot_c = fminf(sqrtf(sum_all2 * 2.0f) / norm_d, 60.0f);
        const float rate = (tot_c >= 4.0f && sum_all2 > 1e-12f) ? (weighted_f / sum_all2) : 0.0f;
        s_red[0] = slow_c;
        s_red[1] = fast_c;
        s_red[2] = rate;
    }
    __syncthreads();
    *out_slow = s_red[0];
    *out_fast = s_red[1];
    *out_rate = s_red[2];
}

__device__ float dev_compute_acf_window(
    const float* __restrict__ wav,
    int wav_len,
    int w0,
    int w1,
    uint32_t sr,
    double f0,
    float* __restrict__ s_x,   // >= 6144 floats (in s_fft)
    float* __restrict__ s_red, // >= 64 floats
    int tid,
    int bdim
) {
    int end = (w1 < wav_len) ? w1 : wav_len;
    if (f0 < 40.0 || end <= w0 + 64) return 0.0f;
    int wlen = end - w0;
    if (wlen > 6144) wlen = 6144;
    if (wlen < 64) return 0.0f;

    float l_sum = 0.0f;
    for (int i = tid; i < wlen; i += bdim) {
        l_sum += __ldg(&wav[w0 + i]);
    }
    const float sum_x = block_reduce_sum(l_sum, s_red, tid, bdim);
    const float mean_x = sum_x / (float)wlen;

    float l_x2 = 0.0f;
    for (int i = tid; i < wlen; i += bdim) {
        const float d = __ldg(&wav[w0 + i]) - mean_x;
        s_x[i] = d;
        l_x2 += d * d;
    }
    const float tot_x2 = block_reduce_sum(l_x2, s_red, tid, bdim);
    if (tot_x2 <= 1e-6f * (float)wlen) return 0.0f;

    const double t0 = (double)sr / f0;
    int l0 = (int)llround(t0 * 0.94);
    if (l0 < 4) l0 = 4;
    int l1 = (int)llround(t0 * 1.06);
    if (l1 <= l0 || l1 + 32 > wlen) return 0.0f;
    const int step = (l1 > l0 + 31) ? ((l1 - l0 + 30) / 31) : 1;
    const int n_lags = (l1 - l0) / step + 1;

    const int lag_idx = tid >> 3;
    const int sub = tid & 7;
    float num = 0.0f, d1 = 0.0f, d2 = 0.0f;
    if (lag_idx < n_lags) {
        const int lag = l0 + lag_idx * step;
        const int n_p = wlen - lag;
        for (int i = sub; i < n_p; i += 8) {
            const float a = s_x[i];
            const float b = s_x[i + lag];
            num += a * b;
            d1 += a * a;
            d2 += b * b;
        }
    }
    num += __shfl_xor_sync(0xFFFFFFFFu, num, 4);
    d1  += __shfl_xor_sync(0xFFFFFFFFu, d1, 4);
    d2  += __shfl_xor_sync(0xFFFFFFFFu, d2, 4);
    num += __shfl_xor_sync(0xFFFFFFFFu, num, 2);
    d1  += __shfl_xor_sync(0xFFFFFFFFu, d1, 2);
    d2  += __shfl_xor_sync(0xFFFFFFFFu, d2, 2);
    num += __shfl_xor_sync(0xFFFFFFFFu, num, 1);
    d1  += __shfl_xor_sync(0xFFFFFFFFu, d1, 1);
    d2  += __shfl_xor_sync(0xFFFFFFFFu, d2, 1);
    if (lag_idx < n_lags && sub == 0) {
        s_red[lag_idx] = num / fmaxf(sqrtf(d1 * d2), 1e-12f);
    }
    __syncthreads();

    if (tid == 0) {
        float best_acf = 0.0f;
        for (int li = 0; li < n_lags; ++li) {
            if (s_red[li] > best_acf) best_acf = s_red[li];
        }
        if (best_acf > 1.0f) best_acf = 1.0f;
        s_red[32] = best_acf;
    }
    __syncthreads();
    const float res = s_red[32];
    __syncthreads();
    return res;
}

// ============================================================================
// Stage 2b: Full-GPU AudioFeatures Extraction Kernel
// Launch: gridDim.x = batch_size, blockDim.x = 256 (1 thread-block per note)
// Operates directly on d_samples in VRAM -> zero D2H waveform copy!
// ============================================================================

extern "C" __global__ void resid_fp_extract_features_batch(
    const float* __restrict__ samples_in,      // [batch_size * sample_note_stride]
    const float* __restrict__ env_peaks_in,    // [batch_size] or nullptr
    const float* __restrict__ note_gate_sec,   // [batch_size] (< 0 => None) or nullptr
    const FeatureMasksGpu* __restrict__ masks_arr,
    const int32_t* __restrict__ mask_indices,  // [batch_size] or nullptr (use 0)
    float* __restrict__ scratch_buf,           // [batch_size * RESID_FEAT_SCRATCH_FLOATS]
    GpuAudioFeatures* __restrict__ out_feats,  // [batch_size]
    int32_t batch_size,
    int32_t n_out_samples,
    int32_t sample_note_stride,
    float env_peak_scalar
) {
    const int note_idx = (int)blockIdx.x;
    if (note_idx >= batch_size) return;

    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x; // 256

    const int mask_idx = (mask_indices != nullptr) ? mask_indices[note_idx] : 0;
    const FeatureMasksGpu* __restrict__ m = &masks_arr[mask_idx];

    const float* __restrict__ wav = samples_in + (size_t)note_idx * (size_t)sample_note_stride;
    const int wav_len = n_out_samples;
    const uint32_t sr = m->sr;
    const int hop = m->hop;
    const int win_len = m->win_len;
    const int n_bins = m->n_bins;
    const int m_main = m->m_main;

    int n_frames = (wav_len >= win_len) ? ((wav_len - win_len) / hop + 1) : 1;
    if (n_frames > RESID_FEAT_MAX_FRAMES) n_frames = RESID_FEAT_MAX_FRAMES;

    // Shared memory layout (~40.2 KB total < 48 KB default limit on SM 8.9)
    __shared__ float2 s_fft[RESID_FEAT_MAX_M_MAIN]; // 32,768 B
    __shared__ float s_red[256];                    // 1,024 B
    __shared__ float s_rms_env[RESID_FEAT_MAX_FRAMES];      // 1,024 B
    __shared__ float s_norm_rms[RESID_FEAT_MAX_FRAMES];     // 1,024 B
    __shared__ float s_dc_ratio[RESID_FEAT_MAX_FRAMES];     // 1,024 B
    __shared__ float s_centroid_oct[RESID_FEAT_MAX_FRAMES]; // 1,024 B
    __shared__ float s_sub_ratio[RESID_FEAT_MAX_FRAMES];    // 1,024 B
    __shared__ float s_inter_ratio[RESID_FEAT_MAX_FRAMES];  // 1,024 B
    __shared__ int32_t s_i[32];                             // 128 B
    __shared__ float s_f[32];                               // 128 B

    // Alias upper half of s_fft for dual-frame power spectra during STFT unpacking
    float* s_pow_dual = (float*)(&s_fft[m_main >> 1]);

    // Global scratch slices for this note (16,384 floats total)
    float* sc = scratch_buf + (size_t)note_idx * (size_t)RESID_FEAT_SCRATCH_FLOATS;
    float* g_norm_harm = sc;                  // [256 * 16] = 4,096
    float* g_norm_erb  = sc + 4096;           // [256 * 24] = 6,144
    float* g_mean_pow  = sc + 10240;          // [1,028]
    float* g_rs_bpow   = sc + 11268;          // [96 * 9] = 864
    float* g_s_fmax    = sc + 12132;          // [96]
    float* g_s_shape   = sc + 12228;          // [96 * 9] = 864

    GpuAudioFeatures* __restrict__ dst = &out_feats[note_idx];

    // Zero g_mean_pow
    for (int b = tid; b < n_bins; b += bdim) {
        g_mean_pow[b] = 0.0f;
    }

    // ------------------------------------------------------------------------
    // Stage A: raw_rms, raw_peak, rms_env[0..n_frames], gate_f, rise_frame
    // ------------------------------------------------------------------------
    float local_sq = 0.0f;
    float local_pk = 0.0f;
    for (int i = tid; i < wav_len; i += bdim) {
        const float v = __ldg(&wav[i]);
        local_sq += v * v;
        const float av = fabsf(v);
        if (av > local_pk) local_pk = av;
    }
    const float total_sq = block_reduce_sum(local_sq, s_red, tid, bdim);
    const float raw_peak = block_reduce_max(local_pk, s_red, tid, bdim);
    if (tid == 0) {
        s_f[0] = (wav_len > 0) ? sqrtf(total_sq / (float)wav_len) : 0.0f;
        s_f[1] = raw_peak;
        s_f[2] = (env_peaks_in != nullptr) ? env_peaks_in[note_idx] : env_peak_scalar;
    }
    __syncthreads();

    // 1 warp per frame: coalesced loads + warp-shuffle reduction, 1 __syncthreads() total!
    {
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        for (int f = warp; f < n_frames; f += n_warps) {
            const int s0 = f * hop;
            float f_sq = 0.0f;
            for (int i = lane; i < win_len; i += 32) {
                const int idx = s0 + i;
                const float v = (idx < wav_len) ? __ldg(&wav[idx]) : 0.0f;
                f_sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(f_sq);
            if (lane == 0) {
                s_rms_env[f] = sqrtf(sum_sq / (float)win_len + 1e-8f);
            }
        }
        __syncthreads();
    }

    if (tid == 0) {
        float max_rms = 0.0f;
        for (int f = 0; f < n_frames; ++f) {
            if (s_rms_env[f] > max_rms) max_rms = s_rms_env[f];
        }
        float* sort_tmp = (float*)s_fft;
        float p95 = dev_percentile_active(s_rms_env, n_frames, 95, 100, 0.05f, sort_tmp);
        p95 = fmaxf(fmaxf(p95, max_rms * 0.25f), 1e-6f);
        for (int f = 0; f < n_frames; ++f) {
            const float nr = s_rms_env[f] / (p95 + 1e-6f);
            s_norm_rms[f] = nr;
            dst->rms[f] = nr;
        }

        const float gs = (note_gate_sec != nullptr) ? note_gate_sec[note_idx] : -1.0f;
        int gate_f = (gs >= 0.0f)
            ? (int)llround((double)gs * RESID_PAL_FPS)
            : ((n_frames > 12) ? (n_frames - 12) : 4);
        if (n_frames > 4) {
            if (gate_f < 2) gate_f = 2;
            if (gate_f > n_frames - 2) gate_f = n_frames - 2;
        } else {
            if (gate_f < 1) gate_f = 1;
            if (gate_f > n_frames) gate_f = n_frames;
        }

        int rise_frame = -1;
        for (int f = 0; f < gate_f; ++f) {
            if (s_norm_rms[f] >= 0.80f) { rise_frame = f; break; }
        }
        if (rise_frame < 0) {
            for (int f = 0; f < n_frames; ++f) {
                if (s_norm_rms[f] >= 0.80f) { rise_frame = f; break; }
            }
        }
        if (rise_frame < 0) rise_frame = 1;

        int att_end = rise_frame + 1;
        if (att_end < 3) att_end = 3;
        if (att_end > gate_f) att_end = gate_f;
        if (att_end < 1) att_end = 1;

        int early_end = att_end + 6;
        if (early_end > gate_f) early_end = gate_f;
        if (early_end < att_end) early_end = att_end;

        int sust_start = 0;
        if (gate_f > 1) {
            sust_start = (early_end > 2) ? early_end : 2;
            if (sust_start > gate_f - 1) sust_start = gate_f - 1;
        }
        int sust_diff = (gate_f > sust_start) ? ((gate_f - sust_start) / 2) : 0;
        if (sust_diff < 1) sust_diff = 1;
        int sust_mid = sust_start + sust_diff;
        if (sust_mid > gate_f) sust_mid = gate_f;

        int rel_mid = (gate_f + 9 < n_frames) ? (gate_f + 9) : n_frames;
        int rel_end = (gate_f + 12 < n_frames) ? (gate_f + 12) : n_frames;

        int att_slice_len = att_end + 4;
        if (att_slice_len < 8) att_slice_len = 8;
        if (att_slice_len > n_frames) att_slice_len = n_frames;
        if (att_slice_len > RESID_FEAT_MAX_ATT_SLICE) att_slice_len = RESID_FEAT_MAX_ATT_SLICE;

        int last_aud_f = 0;
        for (int f = n_frames - 1; f >= 0; --f) {
            if (s_norm_rms[f] >= 0.04f) {
                last_aud_f = f + 1;
                break;
            }
        }

        const float gs_val = (gs >= 0.0f) ? gs : 0.220f;
        const double gate_s = (gs >= 0.0f) ? (double)gs : ((double)gate_f / RESID_PAL_FPS);
        int spec_f1 = n_frames;

        int pitch_s0_init = (int)llround(0.06 * RESID_PAL_FPS);
        if (pitch_s0_init < 2) pitch_s0_init = 2;
        const int nf_m1_init = (n_frames > 0) ? (n_frames - 1) : 0;
        if (pitch_s0_init > nf_m1_init) pitch_s0_init = nf_m1_init;

        s_i[0] = gate_f;
        s_i[1] = rise_frame;
        s_i[2] = att_end;
        s_i[3] = early_end;
        s_i[4] = sust_start;
        s_i[5] = sust_mid;
        s_i[6] = rel_mid;
        s_i[7] = rel_end;
        s_i[8] = att_slice_len;
        s_i[9] = spec_f1;
        s_i[10] = 0; // active_sust_cnt for chroma
        s_i[11] = 0; // active_early_cnt for flatness/crest
        s_i[12] = 0; // active_sust_cnt for flatness/crest
        s_i[13] = pitch_s0_init;
        s_i[14] = last_aud_f;
        s_f[3] = max_rms;
        s_f[4] = gs_val;
        s_f[5] = (float)gate_s;
        s_f[10] = 0.0f;
        s_f[11] = 0.0f;
        s_f[12] = 0.0f;
        s_f[13] = 0.0f;
        for (int k = 0; k < 5; ++k) s_f[14 + k] = 0.0f;
        s_f[19] = 0.0f; // early_pitch top1_dev
        s_f[20] = 0.0f; // early_pitch top2_dev
    }
    __syncthreads();

    const int gate_f = s_i[0];
    const int att_end = s_i[2];
    const int early_end = s_i[3];
    const int sust_start = s_i[4];
    const int sust_mid = s_i[5];
    const int rel_mid = s_i[6];
    const int rel_end = s_i[7];
    const int att_slice_len = s_i[8];
    const int spec_f1 = s_i[9];
    const int last_aud_f = s_i[14];
    const int sust_s0 = (gate_f > sust_start) ? sust_start : 0;
    const int sust_s1 = gate_f;

    // ------------------------------------------------------------------------
    // Stage B: Main STFT via Bluestein FFT (2 real frames packed per complex FFT)
    // ------------------------------------------------------------------------
    const float f0_f32 = m->f0;
    const float f0_floor = f0_f32 * 0.8f;
    const float dc_max_hz = m->dc_max_hz;
    const bool has_sub = (m->has_sub != 0);
    const bool has_inter = (m->has_inter != 0);

    for (int f_pair = 0; f_pair < n_frames; f_pair += 2) {
        const int f0_idx = f_pair;
        const int f1_idx = f_pair + 1;
        const bool has_f1 = (f1_idx < n_frames);
        const int s0_0 = f0_idx * hop;
        const int s0_1 = f1_idx * hop;

        for (int i = tid; i < m_main; i += bdim) {
            if (i < win_len) {
                const float w = __ldg(&m->window[i]);
                const float x0 = ((s0_0 + i < wav_len) ? __ldg(&wav[s0_0 + i]) : 0.0f) * w;
                const float x1 = (has_f1 && (s0_1 + i < wav_len)) ? (__ldg(&wav[s0_1 + i]) * w) : 0.0f;
                const Float2Gpu cw = m->main_chirp_w[i];
                s_fft[i] = c_mul(c_make(x0, x1), c_make(cw.x, cw.y));
            } else {
                s_fft[i] = c_make(0.0f, 0.0f);
            }
        }
        __syncthreads();

        smem_fft_radix2(s_fft, m_main, +1, tid, bdim);

        for (int k = tid; k < m_main; k += bdim) {
            const Float2Gpu bf = m->main_chirp_b_fft[k];
            s_fft[k] = c_mul(s_fft[k], c_make(bf.x, bf.y));
        }
        __syncthreads();

        smem_fft_radix2(s_fft, m_main, -1, tid, bdim);

        // Fuse 1/M inverse-FFT scaling + post-chirp multiply directly into dual-frame power unpacking!
        // Saves 2 __syncthreads() and ~12,000 SMEM ops per frame-pair.
        const float inv_m_main = 1.0f / (float)m_main;
        float* pow0 = s_pow_dual;
        float* pow1 = s_pow_dual + n_bins;
        for (int k = tid; k < n_bins; k += bdim) {
            if (k == 0) {
                const Float2Gpu cw0 = m->main_chirp_w[0];
                const float2 z0 = c_mul(s_fft[0], c_make(cw0.x * inv_m_main, cw0.y * inv_m_main));
                pow0[0] = z0.x * z0.x;
                pow1[0] = z0.y * z0.y;
            } else {
                const Float2Gpu cwa = m->main_chirp_w[k];
                const Float2Gpu cwb = m->main_chirp_w[win_len - k];
                const float2 a = c_mul(s_fft[k], c_make(cwa.x * inv_m_main, cwa.y * inv_m_main));
                const float2 b = c_mul(s_fft[win_len - k], c_make(cwb.x * inv_m_main, cwb.y * inv_m_main));
                const float x0_re = 0.5f * (a.x + b.x);
                const float x0_im = 0.5f * (a.y - b.y);
                const float x1_re = 0.5f * (a.y + b.y);
                const float x1_im = 0.5f * (b.x - a.x);
                pow0[k] = x0_re * x0_re + x0_im * x0_im;
                pow1[k] = x1_re * x1_re + x1_im * x1_im;
            }
        }
        __syncthreads();

        // Reduce both frames f0_idx and (if valid) f1_idx
        for (int half_f = 0; half_f < (has_f1 ? 2 : 1); ++half_f) {
            const int f = f_pair + half_f;
            const float* __restrict__ p_row = (half_f == 0) ? pow0 : pow1;

            // 1 & 2. Harmonics H1..H16 (Warp 0, lanes 0..15) AND 24-Band ERB (Warp 1, lanes 0..23)
            // Execute simultaneously on disjoint warps using warp shuffles -> ZERO __syncthreads()!
            if (tid < 32) {
                float h_val = 0.0f;
                if (tid < 16) {
                    const int b0 = m->harm_b0[tid];
                    const int b1 = m->harm_b1[tid];
                    if (b0 >= 0) {
                        float mx = 0.0f;
                        for (int b = b0; b <= b1; ++b) {
                            const float mag = sqrtf(p_row[b]);
                            if (mag > mx) mx = mag;
                        }
                        h_val = mx;
                    }
                }
                float sq_sum = h_val * h_val;
                #pragma unroll
                for (int off = 8; off > 0; off >>= 1) {
                    sq_sum += __shfl_xor_sync(0xFFFFFFFFu, sq_sum, off);
                }
                if (tid < 16) {
                    const float h_ref = fmaxf(sqrtf(sq_sum), 1e-4f);
                    g_norm_harm[f * 16 + tid] = log1pf((h_val / h_ref) * 6.0f) * m->harm_weights[tid];
                    if (tid < 5 && f >= s_i[13] && s_norm_rms[f] >= 0.04f) {
                        s_f[14 + tid] += h_val;
                    }
                }
            } else if (tid < 64) {
                const int bi = tid - 32;
                float erb_s = 0.0f;
                if (bi < 24) {
                    const int b0 = m->erb_b0[bi];
                    const int b1 = m->erb_b1[bi];
                    for (int b = b0; b < b1; ++b) {
                        erb_s += p_row[b];
                    }
                }
                float max_p = fmaxf(erb_s, 1e-8f);
                #pragma unroll
                for (int off = 16; off > 0; off >>= 1) {
                    max_p = fmaxf(max_p, __shfl_xor_sync(0xFFFFFFFFu, max_p, off));
                }
                if (bi < 24) {
                    const float ratio = fmaxf(erb_s / max_p, 1e-6f);
                    float db = 10.0f * log10f(ratio);
                    if (db < -60.0f) db = -60.0f;
                    if (db > 0.0f) db = 0.0f;
                    g_norm_erb[f * 24 + bi] = db / 60.0f + 1.0f;
                }
            }

            // 3. Sub-rumble, interharmonic, DC ratio, spectral centroid, sustain mean_pow
            float l_tot = 0.0f, l_sub = 0.0f, l_int = 0.0f, l_dc = 0.0f;
            float l_fe = 0.0f, l_wf = 0.0f;
            const bool accum_sust = (f >= sust_s0 && f < sust_s1 && s_norm_rms[f] >= 0.05f);

            for (int b = tid; b < n_bins; b += bdim) {
                const float p = p_row[b];
                l_tot += p;
                if (has_sub && m->sub_mask[b] != 0u) l_sub += p;
                if (has_inter && m->interharm_mask[b] != 0u) l_int += p;
                const float fr = __ldg(&m->freqs[b]);
                if (fr <= dc_max_hz) l_dc += p;
                if (m->valid_f_mask[b] != 0u) {
                    const float mag = sqrtf(p);
                    l_fe += mag;
                    l_wf += mag * fr;
                }
                if (accum_sust) {
                    g_mean_pow[b] += p;
                }
            }
            float tot_p, sub_p, int_p, dc_p, fe_p, wf_p;
            block_reduce_sum6(
                l_tot, l_sub, l_int, l_dc, l_fe, l_wf,
                s_red, tid, bdim,
                &tot_p, &sub_p, &int_p, &dc_p, &fe_p, &wf_p
            );

            if (tid == 0) {
                const float tot8 = tot_p + 1e-8f;
                s_sub_ratio[f] = sub_p / tot8;
                s_inter_ratio[f] = int_p / tot8;
                s_dc_ratio[f] = dc_p / (tot_p + 1e-9f);
                const float chz = wf_p / (fe_p + 1e-7f);
                s_centroid_oct[f] = log2f(fmaxf(chz, f0_floor) / f0_f32);
                if (accum_sust) s_i[10] += 1;
            }
            __syncthreads();

            // 3b. 50..10500 Hz Spectral Flatness & Crest Factor (Early 0..min(gate_f, 7) and Sustain)
            const int early_flat_end = (gate_f < 7) ? gate_f : 7;
            const bool in_early_flat = (f < early_flat_end);
            const bool in_sust_flat = (f >= sust_s0 && f < sust_s1);
            const int flat_b0 = m->flat_b0;
            const int flat_b1 = m->flat_b1;
            const int n_flat = flat_b1 - flat_b0;
            if (n_flat >= 2 && (in_early_flat || in_sust_flat) && s_norm_rms[f] >= 0.05f) {
                float l_sum_m = 0.0f, l_sum_p = 0.0f, l_max_m = 0.0f;
                for (int b = flat_b0 + tid; b < flat_b1; b += bdim) {
                    const float p = p_row[b];
                    const float mag = sqrtf(p);
                    l_sum_m += mag;
                    l_sum_p += p;
                    if (mag > l_max_m) l_max_m = mag;
                }
                float sum_m, sum_p, max_m;
                block_reduce_sum2_max1(
                    l_sum_m, l_sum_p, l_max_m,
                    s_red, tid, bdim,
                    &sum_m, &sum_p, &max_m
                );
                const float inv_nf = 1.0f / (float)n_flat;
                const float mean_m = sum_m * inv_nf;
                const float rms_m = sqrtf(sum_p * inv_nf);
                if (mean_m > 1e-9f && rms_m > 1e-9f) {
                    const float m_floor = mean_m * 1e-4f;
                    float l_sum_log = 0.0f;
                    for (int b = flat_b0 + tid; b < flat_b1; b += bdim) {
                        const float mag = sqrtf(p_row[b]);
                        l_sum_log += logf(fmaxf(mag, m_floor));
                    }
                    const float sum_log = block_reduce_sum(l_sum_log, s_red, tid, bdim);
                    if (tid == 0) {
                        const float flat_f = fminf(fmaxf(expf(sum_log * inv_nf) / mean_m, 0.0f), 1.0f);
                        const float crest_raw = fmaxf(max_m / rms_m, 1.0f);
                        const float crest_f = fminf(fmaxf(logf(crest_raw) / (0.5f * logf((float)n_flat)), 0.0f), 1.0f);
                        if (in_early_flat) {
                            s_f[10] += flat_f;
                            s_f[11] += crest_f;
                            s_i[11] += 1;
                        }
                        if (in_sust_flat) {
                            s_f[12] += flat_f;
                            s_f[13] += crest_f;
                            s_i[12] += 1;
                        }
                    }
                    __syncthreads();
                }

                // 3c. Time-Resolved Attack & Early-Sustain Pitch Deviation (1..early_pitch_end)
                int early_pitch_end = early_end + 4;
                if (early_pitch_end < 12) early_pitch_end = 12;
                if (early_pitch_end > gate_f) early_pitch_end = gate_f;
                if (early_pitch_end > n_frames) early_pitch_end = n_frames;
                if (f >= 1 && f < early_pitch_end && early_pitch_end > 2 && f0_f32 >= 40.0f
                    && s_norm_rms[f] >= 0.08f && tot_p > 1e-10f) {
                    const double df_hz = (double)sr / (double)win_len;
                    const double nyq_hz = (double)sr * 0.45;
                    const double f0_d = (double)f0_f32;
                    if (tid < 73) {
                        const int q = -24 + tid;
                        const double st = (double)q * 0.5;
                        const double fc = f0_d * exp2(st / 12.0);
                        float score = 0.0f;
                        if (fc >= 45.0 && fc * 2.0 < nyq_hz) {
                            auto comb_band_f = [&](double f_c) -> float {
                                if (f_c >= nyq_hz || f_c < 30.0) return 0.0f;
                                const double bw = fmax(f_c * 0.035, df_hz * 0.65);
                                int b0 = (int)floor((f_c - bw) / df_hz);
                                if (b0 < 1) b0 = 1;
                                int b1 = (int)ceil((f_c + bw) / df_hz);
                                if (b1 > n_bins - 1) b1 = n_bins - 1;
                                float pk = 0.0f;
                                for (int b = b0; b <= b1; ++b) {
                                    const float mp = p_row[b];
                                    if (mp > pk) pk = mp;
                                }
                                return pk;
                            };
                            const float h1 = comb_band_f(fc);
                            const float h2 = comb_band_f(2.0 * fc);
                            const float h3 = comb_band_f(3.0 * fc);
                            const float h4 = comb_band_f(4.0 * fc);
                            const float base_w = (fabs(st) <= 0.50) ? 1.15f : 1.0f;
                            score = base_w * (h1 + 0.70f * h2 + 0.50f * h3 + 0.35f * h4) / tot_p;
                        }
                        s_red[tid] = score;
                        s_red[128 + tid] = (float)st;
                    }
                    __syncthreads();
                    if (tid == 0) {
                        float best_score = 0.0f, best_st = 0.0f;
                        for (int i = 0; i < 73; ++i) {
                            if (s_red[i] > best_score) {
                                best_score = s_red[i];
                                best_st = s_red[128 + i];
                            }
                        }
                        if (best_score >= 0.35f) {
                            const float d = fabsf(best_st);
                            if (d >= s_f[19]) {
                                s_f[20] = s_f[19];
                                s_f[19] = d;
                            } else if (d > s_f[20]) {
                                s_f[20] = d;
                            }
                        }
                    }
                    __syncthreads();
                }
            }
        }
    }

    if (tid == 0) {
        dst->early_pitch_dev_st = s_f[20];
    }

    // Reduce harmonic summaries (threads 0..15)
    if (tid < 16) {
        auto mean_h = [&](int s, int e) -> float {
            if (e <= s) return 0.0f;
            float acc = 0.0f;
            for (int f = s; f < e; ++f) acc += g_norm_harm[f * 16 + tid];
            return acc / (float)(e - s);
        };
        const float ah = mean_h(0, att_end);
        const float eh = (early_end > att_end) ? mean_h(att_end, early_end) : ah;
        const float she = (sust_mid > sust_start) ? mean_h(sust_start, sust_mid) : mean_h(sust_s0, sust_s1);
        const float shl = (gate_f > sust_mid) ? mean_h(sust_mid, gate_f) : she;
        float flick = 0.0f;
        if (sust_s1 > sust_s0 + 1) {
            const float mh = mean_h(sust_s0, sust_s1);
            float var = 0.0f;
            for (int f = sust_s0; f < sust_s1; ++f) {
                const float d = g_norm_harm[f * 16 + tid] - mh;
                var += d * d;
            }
            flick = sqrtf(var / (float)(sust_s1 - sust_s0));
        }
        const float rh = (rel_end > gate_f) ? mean_h(gate_f, rel_end) : g_norm_harm[(n_frames - 1) * 16 + tid];
        dst->att_harm[tid] = ah;
        dst->early_harm[tid] = eh;
        dst->sust_harm_early[tid] = she;
        dst->sust_harm_late[tid] = shl;
        dst->sust_harm_flicker[tid] = flick;
        dst->rel_harm[tid] = rh;
    }

    // Reduce ERB summaries (threads 0..23) + copy att_erb_seq
    if (tid < 24) {
        auto mean_e = [&](int s, int e) -> float {
            if (e <= s) return 0.0f;
            float acc = 0.0f;
            for (int f = s; f < e; ++f) acc += g_norm_erb[f * 24 + tid];
            return acc / (float)(e - s);
        };
        const float ae = mean_e(0, att_end);
        const float see = (sust_mid > sust_start) ? mean_e(sust_start, sust_mid) : mean_e(sust_s0, sust_s1);
        const float sel = (gate_f > sust_mid) ? mean_e(sust_mid, gate_f) : see;
        const float se = mean_e(sust_s0, sust_s1);
        const float re = (rel_end > gate_f) ? mean_e(gate_f, rel_end) : sel;
        dst->att_erb[tid] = ae;
        dst->sust_erb_early[tid] = see;
        dst->sust_erb_late[tid] = sel;
        dst->sust_erb[tid] = se;
        dst->rel_erb[tid] = re;
        for (int f = 0; f < att_slice_len; ++f) {
            dst->att_erb_seq[f * 24 + tid] = g_norm_erb[f * 24 + tid];
        }
    }
    __syncthreads();

    // Thread 0 computes ERB roughness, interior spec jumps, dc_thump, centroid, sub/inter, RMS segments
    if (tid == 0) {
        // Roughness
        const int rough_s0 = (gate_f >= 3) ? 1 : ((gate_f >= 2) ? 0 : 0);
        const int r_s0 = (gate_f > rough_s0 + 1) ? rough_s0 : 0;
        const int r_s1 = gate_f;
        float spec_roughness = 0.0f;
        if (r_s1 > r_s0 + 2) {
            float sum_d = 0.0f, max_d = 0.0f;
            int cnt_d = 0;
            for (int f = r_s0; f < r_s1 - 1; ++f) {
                if (s_norm_rms[f] >= 0.03f && s_norm_rms[f + 1] >= 0.03f) {
                    float s = 0.0f;
                    for (int bi = 0; bi < 24; ++bi) {
                        const float d = g_norm_erb[(f + 1) * 24 + bi] - g_norm_erb[f * 24 + bi];
                        s += d * d * m->erb_error_weights[bi];
                    }
                    const float sd = sqrtf(s);
                    sum_d += sd;
                    if (sd > max_d) max_d = sd;
                    cnt_d++;
                }
            }
            if (cnt_d > 0) spec_roughness = (sum_d / (float)cnt_d) + 0.65f * max_d;
        }
        float amp_roughness = 0.0f;
        if (r_s1 > r_s0 + 2) {
            const int nd = r_s1 - 1 - r_s0;
            float mean_d = 0.0f;
            for (int f = r_s0; f < r_s1 - 1; ++f) mean_d += (s_norm_rms[f + 1] - s_norm_rms[f]);
            mean_d /= (float)nd;
            float var = 0.0f;
            for (int f = r_s0; f < r_s1 - 1; ++f) {
                const float d = (s_norm_rms[f + 1] - s_norm_rms[f]) - mean_d;
                var += d * d;
            }
            amp_roughness = sqrtf(var / (float)nd);
        }

        // Interior spectral jump, ERB bursts, upward mid/high ERB jump, DC thump
        const int spec_f0 = (gate_f > 0) ? 1 : 0;
        float max_spec_jump = 0.0f, max_hf_erb_burst = 0.0f, max_full_erb_burst = 0.0f, max_erb_notch = 0.0f;
        float max_up_erb_jump = 0.0f, max_dc_thump = 0.0f;
        if (spec_f1 > spec_f0 + 1) {
            for (int f = spec_f0 + 1; f < spec_f1; ++f) {
                if (s_norm_rms[f - 1] >= 0.05f && s_norm_rms[f] >= 0.05f) {
                    if (f != gate_f) {
                        float* diffs = (float*)s_fft;
                        float l1 = 0.0f;
                        for (int b = 0; b < 24; ++b) {
                            const float d = fabsf(g_norm_erb[f * 24 + b] - g_norm_erb[(f - 1) * 24 + b]);
                            diffs[b] = d;
                            l1 += d;
                        }
                        for (int i = 1; i < 24; ++i) {
                            float k = diffs[i];
                            int j = i - 1;
                            while (j >= 0 && diffs[j] > k) { diffs[j + 1] = diffs[j]; --j; }
                            diffs[j + 1] = k;
                        }
                        float top6 = 0.0f;
                        for (int b = 18; b < 24; ++b) top6 += diffs[b];
                        const float sj = 0.4f * (l1 / 24.0f) + 0.6f * (top6 / 6.0f);
                        if (sj > max_spec_jump) max_spec_jump = sj;
                    }

                    const bool has_f2 = (f >= spec_f0 + 2 && s_norm_rms[f - 2] >= 0.05f);
                    float* up_diffs = (float*)s_fft;
                    float up_sum = 0.0f;
                    for (int bi = 0; bi < 18; ++bi) {
                        const int b = 6 + bi;
                        const float u1 = fmaxf(g_norm_erb[f * 24 + b] - g_norm_erb[(f - 1) * 24 + b], 0.0f);
                        const float u2 = has_f2
                            ? fmaxf(g_norm_erb[f * 24 + b] - g_norm_erb[(f - 2) * 24 + b], 0.0f)
                            : 0.0f;
                        const float u = fmaxf(u1, 0.85f * u2);
                        up_diffs[bi] = u;
                        up_sum += u;
                    }
                    for (int i = 1; i < 18; ++i) {
                        float k = up_diffs[i];
                        int j = i - 1;
                        while (j >= 0 && up_diffs[j] > k) { up_diffs[j + 1] = up_diffs[j]; --j; }
                        up_diffs[j + 1] = k;
                    }
                    float top6_up = 0.0f;
                    for (int bi = 12; bi < 18; ++bi) top6_up += up_diffs[bi];
                    const float uj = 0.4f * (up_sum / 18.0f) + 0.6f * (top6_up / 6.0f);
                    if (uj > max_up_erb_jump) max_up_erb_jump = uj;

                    const float dc_j1 = fmaxf(s_dc_ratio[f] - s_dc_ratio[f - 1], 0.0f);
                    if (dc_j1 > max_dc_thump) max_dc_thump = dc_j1;

                    if (f + 1 < spec_f1 && s_norm_rms[f + 1] >= 0.05f) {
                        float hf_sp = 0.0f, full_sp = 0.0f, notch_sum = 0.0f;
                        for (int b = 0; b < 24; ++b) {
                            const float prev_b = g_norm_erb[(f - 1) * 24 + b];
                            const float next_b = g_norm_erb[(f + 1) * 24 + b];
                            const float cur_b = g_norm_erb[f * 24 + b];
                            const float nb = 0.5f * (prev_b + next_b);
                            const float diff = cur_b - nb;
                            full_sp += fabsf(diff) * m->erb_error_weights[b];
                            if (b >= 12 && diff > 0.0f) hf_sp += diff;
                            const float bridge = fminf(prev_b, next_b);
                            if (bridge > cur_b) notch_sum += (bridge - cur_b);
                        }
                        const float avg_hf = hf_sp / 12.0f;
                        const float avg_notch = notch_sum / 24.0f;
                        if (avg_hf > max_hf_erb_burst) max_hf_erb_burst = avg_hf;
                        if (full_sp > max_full_erb_burst) max_full_erb_burst = full_sp;
                        if (avg_notch > max_erb_notch) max_erb_notch = avg_notch;
                        const float dc_s2 = fmaxf(s_dc_ratio[f] - 0.5f * (s_dc_ratio[f - 1] + s_dc_ratio[f + 1]), 0.0f);
                        if (dc_s2 > max_dc_thump) max_dc_thump = dc_s2;
                    }
                }
            }
        }

        // Sub-rumble & interharm across audible post-attack frames (fallback to sustain)
        float sub_rumble = 0.0f, interharm_ratio = 0.0f;
        if (has_sub || has_inter) {
            float ss = 0.0f, si = 0.0f;
            int aud_cnt = 0;
            const int aud_end = (last_aud_f < n_frames) ? last_aud_f : n_frames;
            for (int f = att_end; f < aud_end; ++f) {
                if (s_norm_rms[f] >= 0.04f) {
                    ss += s_sub_ratio[f];
                    si += s_inter_ratio[f];
                    ++aud_cnt;
                }
            }
            if (aud_cnt == 0 && sust_s1 > sust_s0) {
                for (int f = sust_s0; f < sust_s1; ++f) {
                    ss += s_sub_ratio[f];
                    si += s_inter_ratio[f];
                    ++aud_cnt;
                }
            }
            if (aud_cnt > 0) {
                const float cnt = (float)aud_cnt;
                if (has_sub) sub_rumble = ss / cnt;
                if (has_inter) interharm_ratio = si / cnt;
            }
        }

        // Centroid trajectory
        float att_c = 0.0f;
        for (int f = 0; f < att_end; ++f) att_c += s_centroid_oct[f];
        att_c /= (float)att_end;
        float early_c = att_c;
        if (early_end > att_end) {
            float s = 0.0f;
            for (int f = att_end; f < early_end; ++f) s += s_centroid_oct[f];
            early_c = s / (float)(early_end - att_end);
        }
        float sust_c = early_c;
        if (gate_f > sust_start) {
            float num = 0.0f, den = 0.0f;
            for (int f = sust_start; f < gate_f; ++f) {
                if (s_norm_rms[f] >= 0.03f) {
                    const float w = fmaxf(s_norm_rms[f] * s_norm_rms[f], 1e-8f);
                    num += s_centroid_oct[f] * w;
                    den += w;
                }
            }
            if (den > 0.0f) sust_c = num / den;
        }

        // RMS stage averages & early decay curve
        float sust_early_rms = s_norm_rms[n_frames - 1];
        if (sust_mid > sust_start) {
            float s = 0.0f;
            for (int f = sust_start; f < sust_mid; ++f) s += s_norm_rms[f];
            sust_early_rms = s / (float)(sust_mid - sust_start);
        }
        float sust_late_rms = sust_early_rms;
        if (gate_f > sust_mid) {
            float s = 0.0f;
            for (int f = sust_mid; f < gate_f; ++f) s += s_norm_rms[f];
            sust_late_rms = s / (float)(gate_f - sust_mid);
        }
        float rel_rms = 0.0f;
        if (rel_mid > gate_f) {
            float s = 0.0f;
            for (int f = gate_f; f < rel_mid; ++f) s += s_norm_rms[f];
            rel_rms = s / (float)(rel_mid - gate_f);
        }
        float rel_late_rms = 0.0f;
        if (n_frames > rel_mid) {
            float s = 0.0f;
            for (int f = rel_mid; f < n_frames; ++f) s += s_norm_rms[f];
            rel_late_rms = s / (float)(n_frames - rel_mid);
        }

        int ed_len = (gate_f < 16) ? gate_f : 16;
        ed_len = (ed_len > 1) ? (ed_len - 1) : 0;
        if (ed_len > 15) ed_len = 15;
        for (int k = 0; k < ed_len; ++k) dst->early_decay_curve[k] = s_norm_rms[1 + k];

        dst->raw_rms = s_f[0];
        dst->raw_peak = s_f[1];
        dst->env_peak = s_f[2];
        dst->rise_frame = s_i[1];
        dst->att_slice_len = att_slice_len;
        dst->gate_frames = gate_f;
        dst->n_frames = n_frames;
        dst->early_decay_len = ed_len;
        dst->sust_early_rms = sust_early_rms;
        dst->sust_late_rms = sust_late_rms;
        dst->rel_rms = rel_rms;
        dst->rel_late_rms = rel_late_rms;
        dst->spec_roughness = spec_roughness;
        dst->amp_roughness = amp_roughness;
        dst->max_interior_spec_jump = max_spec_jump;
        dst->max_interior_hf_erb_burst = max_hf_erb_burst;
        dst->max_interior_full_erb_burst = max_full_erb_burst;
        dst->max_interior_up_erb_jump = max_up_erb_jump;
        dst->max_interior_dc_thump = max_dc_thump;
        dst->max_interior_erb_notch = max_erb_notch;
        dst->sub_rumble = sub_rumble;
        dst->interharm_ratio = interharm_ratio;
        const float ef = (s_i[11] > 0) ? (s_f[10] / (float)s_i[11]) : 0.0f;
        const float ec = (s_i[11] > 0) ? (s_f[11] / (float)s_i[11]) : 0.0f;
        const float sf = (s_i[12] > 0) ? (s_f[12] / (float)s_i[12]) : ef;
        const float sc = (s_i[12] > 0) ? (s_f[13] / (float)s_i[12]) : ec;
        dst->early_flatness = ef;
        dst->early_crest = ec;
        dst->sust_flatness = sf;
        dst->sust_crest = sc;
        dst->att_centroid = att_c;
        dst->early_centroid = early_c;
        dst->sust_centroid = sust_c;
        dst->centroid_drop = att_c - sust_c;
    }
    __syncthreads();

    // ------------------------------------------------------------------------
    // Stage B2: Chroma Vector & Comb Pitch (from g_mean_pow cached in s_fft)
    // ------------------------------------------------------------------------
    {
        float* s_mp = (float*)s_fft; // 1,025 floats (4.1 KB) cached in SMEM
        float l_tot_p = 0.0f;
        for (int b = tid; b < n_bins; b += bdim) {
            const float mp = g_mean_pow[b];
            s_mp[b] = mp;
            l_tot_p += mp;
        }
        const float tot_p = block_reduce_sum(l_tot_p, s_red, tid, bdim);
        const int active_cnt = s_i[10];

        if (active_cnt > 0 && f0_f32 >= 40.0f) {
            // Bit-deterministic per-thread chroma accumulation in unused s_fft tail (0 atomics, 0 spills).
            double* s_thr_chroma = (double*)(s_mp + 1026);
            #pragma unroll
            for (int c = 0; c < 12; ++c) {
                s_thr_chroma[tid * 12 + c] = 0.0;
            }

            const double df_hz = (double)sr / (double)win_len;
            const double nyq_hz = (double)sr * 0.45;
            const double f0_d = (double)f0_f32;
            const double f_lo_c = fmax(f0_d * 0.75, 40.0);
            const double f_hi_c = fmin(fmin(nyq_hz, f0_d * 8.5), 3600.0);

            for (int b = 1 + tid; b < n_bins; b += bdim) {
                const double fr = (double)__ldg(&m->freqs[b]);
                if (fr >= f_lo_c && fr <= f_hi_c) {
                    const double st = 12.0 * log2(fr / f0_d);
                    const double nearest = round(st);
                    if (fabs(st - nearest) <= 0.45) {
                        int cls = ((int)nearest) % 12;
                        if (cls < 0) cls += 12;
                        const double w_sal = 1.0 / (1.0 + 0.35 * fmax(st / 12.0, 0.0));
                        s_thr_chroma[tid * 12 + cls] += sqrt((double)fmaxf(s_mp[b], 0.0f)) * w_sal;
                    }
                }
            }
            __syncthreads();

            double* s_c_sum = (double*)s_red; // 12 doubles = 96 bytes << 1024 B s_red
            if (tid < 12) {
                double acc = 0.0;
                for (int t = 0; t < bdim; ++t) {
                    acc += s_thr_chroma[t * 12 + tid];
                }
                s_c_sum[tid] = acc;
            }
            __syncthreads();

            if (tid == 0) {
                double n2 = 0.0;
                for (int cls = 0; cls < 12; ++cls) n2 += s_c_sum[cls] * s_c_sum[cls];
                const double cn = sqrt(n2);
                for (int cls = 0; cls < 12; ++cls) {
                    dst->chroma_vec[cls] = (cn > 1e-9) ? (float)(s_c_sum[cls] / cn) : 0.0f;
                }
            }
            __syncthreads();

            // Comb pitch across 125 candidates q = -20..=104 (reads s_mp from SMEM!)
            if (tot_p > 1e-10f) {
                float score = 0.0f;
                float st_val = 0.0f;
                if (tid < 125) {
                    const int q = -20 + tid;
                    const double st = (double)q * 0.25;
                    st_val = (float)st;
                    const double fc = f0_d * exp2(st / 12.0);
                    if (fc >= 45.0 && fc * 2.0 < nyq_hz) {
                        auto comb_band = [&](double f_c) -> float {
                            if (f_c >= nyq_hz || f_c < 30.0) return 0.0f;
                            const double bw = fmax(f_c * 0.035, df_hz * 0.65);
                            int b0 = (int)floor((f_c - bw) / df_hz);
                            if (b0 < 1) b0 = 1;
                            int b1 = (int)ceil((f_c + bw) / df_hz);
                            if (b1 > n_bins - 1) b1 = n_bins - 1;
                            float pk = 0.0f;
                            for (int b = b0; b <= b1; ++b) {
                                const float mp = s_mp[b];
                                if (mp > pk) pk = mp;
                            }
                            return pk;
                        };
                        const float h1 = comb_band(fc);
                        const float h2 = comb_band(2.0 * fc);
                        const float h3 = comb_band(3.0 * fc);
                        const float h4 = comb_band(4.0 * fc);
                        const float base_w = (fabs(st) <= 0.50) ? 1.15f : 1.0f;
                        score = base_w * (h1 + 0.70f * h2 + 0.50f * h3 + 0.35f * h4) / tot_p;
                    }
                    s_red[tid] = score;
                    s_red[128 + tid] = st_val;
                }
                __syncthreads();
                if (tid == 0) {
                    float best_score = 0.0f, best_st = 0.0f;
                    for (int i = 0; i < 125; ++i) {
                        if (s_red[i] > best_score) {
                            best_score = s_red[i];
                            best_st = s_red[128 + i];
                        }
                    }
                    dst->tonal_pitch_st = best_st;
                    dst->tonal_strength = fminf(fmaxf(best_score, 0.0f), 1.0f);
                }
            } else if (tid == 0) {
                dst->tonal_pitch_st = 0.0f;
                dst->tonal_strength = 0.0f;
            }
        } else if (tid == 0) {
            for (int cls = 0; cls < 12; ++cls) dst->chroma_vec[cls] = 0.0f;
            dst->tonal_pitch_st = 0.0f;
            dst->tonal_strength = 0.0f;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage C: Pitch-Adaptive Fine Onset RMS (loss.rs:607-665)
    // Use s_fft as scratch for e_rms_full (up to ~700 floats)
    // ------------------------------------------------------------------------
    {
        float* s_erms = (float*)s_fft;
        const float gs_val = s_f[4];
        const double onset_sec_cap = fmin((double)gs_val, 0.220);
        const double rise_sec_cap = fmax(fmin((double)gs_val, 0.95), onset_sec_cap);
        const int e_hop = m->e_hop;
        const int e_win = m->e_win;

        int e_len = (int)llround(onset_sec_cap * (double)sr) + e_win;
        if (e_len > wav_len) e_len = wav_len;
        if (e_len < e_win + e_hop * 3) e_len = e_win + e_hop * 3;
        int n_eframes = (e_len - e_win) / e_hop + 1;
        if (n_eframes < 4) n_eframes = 4;
        if (n_eframes > RESID_FEAT_MAX_EFRAMES) n_eframes = RESID_FEAT_MAX_EFRAMES;

        int r_len = (int)llround(rise_sec_cap * (double)sr) + e_win;
        if (r_len > wav_len) r_len = wav_len;
        if (r_len < e_len) r_len = e_len;
        int n_rframes = (r_len - e_win) / e_hop + 1;
        if (n_rframes < n_eframes) n_rframes = n_eframes;
        if (n_rframes > 1024) n_rframes = 1024;

        const int take_r = (wav_len < r_len) ? wav_len : r_len;
        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        const float inv_ewin = 1.0f / (float)e_win;
        float l_emax = 0.0f;
        for (int i = warp; i < n_rframes; i += n_warps) {
            const int s0 = i * e_hop;
            float sq = 0.0f;
            for (int j = lane; j < e_win; j += 32) {
                const int idx = s0 + j;
                const float v = (idx < take_r) ? __ldg(&wav[idx]) : 0.0f;
                sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(sq);
            if (lane == 0) {
                const float r = sqrtf(sum_sq * inv_ewin + 1e-9f);
                s_erms[i] = r;
                if (r > l_emax) l_emax = r;
            }
        }
        const float e_rms_max = block_reduce_max(l_emax, s_red, tid, bdim);

        if (tid == 0) {
            const float glob_rms_peak = fmaxf(fmaxf(s_f[3], e_rms_max), 1e-6f);
            for (int i = 0; i < n_eframes; ++i) {
                dst->onset_rms_fine[i] = s_erms[i] / glob_rms_peak;
            }
            dst->n_eframes = n_eframes;

            const double early_cap = fmin((double)gs_val, 0.250);
            int early_win_n = (int)llround(early_cap * (double)sr / (double)e_hop);
            if (early_win_n < 4) early_win_n = 4;
            if (early_win_n > n_rframes) early_win_n = n_rframes;
            float early_peak = 1e-6f;
            for (int i = 0; i < early_win_n; ++i) {
                if (s_erms[i] > early_peak) early_peak = s_erms[i];
            }
            float init_energy = 0.0f;
            const int ie_n = (early_win_n < 4) ? early_win_n : 4;
            for (int i = 0; i < ie_n; ++i) {
                const float er = s_erms[i] / early_peak;
                if (er > init_energy) init_energy = er;
            }
            const float hi_thresh = (init_energy >= 0.20f) ? 0.50f : 0.75f;
            const float ms_per_ehop = 1000.0f * (float)e_hop / (float)sr;
            float t10_ms = 0.0f;
            for (int i = 0; i < early_win_n; ++i) {
                if ((s_erms[i] / early_peak) >= 0.10f) { t10_ms = (float)i * ms_per_ehop; break; }
            }
            float thi_ms = (float)early_win_n * ms_per_ehop;
            for (int i = 0; i < early_win_n; ++i) {
                if ((s_erms[i] / early_peak) >= hi_thresh) { thi_ms = (float)i * ms_per_ehop; break; }
            }
            float onset_rise_ms = fmaxf(thi_ms - t10_ms, 0.0f);
            if (init_energy >= 0.20f && onset_rise_ms > 8.0f) {
                const float cap = 3.0f + (1.0f - fminf(init_energy, 1.0f)) * 6.0f;
                if (onset_rise_ms > cap) onset_rise_ms = cap;
            }
            dst->onset_rise_ms = onset_rise_ms;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage D: Short-Window Onset STFT (loss.rs:667-774)
    // ------------------------------------------------------------------------
    {
        const float gs_val = s_f[4];
        const double onset_sec_cap = fmin((double)gs_val, 0.220);
        const double rise_sec_cap = fmax(fmin((double)gs_val, 0.95), onset_sec_cap);
        const int s_hop = m->s_hop;
        const int s_win = m->s_win;
        const int s_nbins = m->s_nbins;
        const int m_short = m->m_short;

        int onset_samp_len = (int)llround(onset_sec_cap * (double)sr) + s_win;
        if (onset_samp_len > wav_len) onset_samp_len = wav_len;
        if (onset_samp_len < s_win + s_hop * 3) onset_samp_len = s_win + s_hop * 3;
        int n_sframes = (onset_samp_len - s_win) / s_hop + 1;
        if (n_sframes < 4) n_sframes = 4;
        if (n_sframes > RESID_FEAT_MAX_SFRAMES) n_sframes = RESID_FEAT_MAX_SFRAMES;

        int r_s_len = (int)llround(rise_sec_cap * (double)sr) + s_win;
        if (r_s_len > wav_len) r_s_len = wav_len;
        if (r_s_len < onset_samp_len) r_s_len = onset_samp_len;
        int n_rsframes = (r_s_len - s_win) / s_hop + 1;
        if (n_rsframes < n_sframes) n_rsframes = n_sframes;
        const int take_rs = (wav_len < r_s_len) ? wav_len : r_s_len;

        float* s_pow_sdual = (float*)(&s_fft[m_short >> 1]);
        float s_glob_ref_local = 1e-8f;

        for (int f_pair = 0; f_pair < n_rsframes; f_pair += 2) {
            const int f0_idx = f_pair;
            const int f1_idx = f_pair + 1;
            const bool has_f1 = (f1_idx < n_rsframes);
            const int s0_0 = f0_idx * s_hop;
            const int s0_1 = f1_idx * s_hop;

            for (int i = tid; i < m_short; i += bdim) {
                if (i < s_win) {
                    const float w = __ldg(&m->s_window[i]);
                    const float x0 = ((s0_0 + i < take_rs) ? __ldg(&wav[s0_0 + i]) : 0.0f) * w;
                    const float x1 = (has_f1 && (s0_1 + i < take_rs)) ? (__ldg(&wav[s0_1 + i]) * w) : 0.0f;
                    const Float2Gpu cw = m->short_chirp_w[i];
                    s_fft[i] = c_mul(c_make(x0, x1), c_make(cw.x, cw.y));
                } else {
                    s_fft[i] = c_make(0.0f, 0.0f);
                }
            }
            __syncthreads();

            smem_fft_radix2(s_fft, m_short, +1, tid, bdim);

            for (int k = tid; k < m_short; k += bdim) {
                const Float2Gpu bf = m->short_chirp_b_fft[k];
                s_fft[k] = c_mul(s_fft[k], c_make(bf.x, bf.y));
            }
            __syncthreads();

            smem_fft_radix2(s_fft, m_short, -1, tid, bdim);

            const float inv_m_short = 1.0f / (float)m_short;
            float* sp0 = s_pow_sdual;
            float* sp1 = s_pow_sdual + s_nbins;
            for (int k = tid; k < s_nbins; k += bdim) {
                if (k == 0) {
                    const Float2Gpu cw0 = m->short_chirp_w[0];
                    const float2 z0 = c_mul(s_fft[0], c_make(cw0.x * inv_m_short, cw0.y * inv_m_short));
                    sp0[0] = z0.x * z0.x;
                    sp1[0] = z0.y * z0.y;
                } else {
                    const Float2Gpu cwa = m->short_chirp_w[k];
                    const Float2Gpu cwb = m->short_chirp_w[s_win - k];
                    const float2 a = c_mul(s_fft[k], c_make(cwa.x * inv_m_short, cwa.y * inv_m_short));
                    const float2 b = c_mul(s_fft[s_win - k], c_make(cwb.x * inv_m_short, cwb.y * inv_m_short));
                    const float x0_re = 0.5f * (a.x + b.x);
                    const float x0_im = 0.5f * (a.y - b.y);
                    const float x1_re = 0.5f * (a.y + b.y);
                    const float x1_im = 0.5f * (b.x - a.x);
                    sp0[k] = x0_re * x0_re + x0_im * x0_im;
                    sp1[k] = x1_re * x1_re + x1_im * x1_im;
                }
            }
            __syncthreads();

            if (tid < 9) {
                const int b0 = m->s_band_b0[tid];
                const int b1 = m->s_band_b1[tid];
                float sum0 = 0.0f;
                for (int b = b0; b < b1; ++b) sum0 += sp0[b];
                if (sum0 > s_glob_ref_local) s_glob_ref_local = sum0;
                if (f0_idx < n_sframes) g_rs_bpow[f0_idx * 9 + tid] = sum0;

                if (has_f1) {
                    float sum1 = 0.0f;
                    for (int b = b0; b < b1; ++b) sum1 += sp1[b];
                    if (sum1 > s_glob_ref_local) s_glob_ref_local = sum1;
                    if (f1_idx < n_sframes) g_rs_bpow[f1_idx * 9 + tid] = sum1;
                }
            }
            __syncthreads();
        }

        const float s_glob_ref = block_reduce_max(s_glob_ref_local, s_red, tid, bdim);
        const float inv_s_glob_ref = 1.0f / s_glob_ref;

        // Parallelize per-frame dB normalization across threads 0..n_sframes-1
        float l_max_fmx = 0.0f;
        if (tid < n_sframes) {
            const int f = tid;
            float f_mx = 0.0f;
            #pragma unroll
            for (int bi = 0; bi < 9; ++bi) {
                const float v = g_rs_bpow[f * 9 + bi];
                if (v > f_mx) f_mx = v;
                float db = 10.0f * log10f(fmaxf(v * inv_s_glob_ref, 1e-6f));
                if (db < -50.0f) db = -50.0f;
                if (db > 0.0f) db = 0.0f;
                dst->onset_spec_fine[f * 9 + bi] = db * 0.02f + 1.0f;
            }
            l_max_fmx = f_mx;
            g_s_fmax[f] = f_mx;
            const float inv_denom = 1.0f / fmaxf(f_mx, 1e-8f);
            #pragma unroll
            for (int bi = 0; bi < 9; ++bi) {
                float db = 10.0f * log10f(fmaxf(g_rs_bpow[f * 9 + bi] * inv_denom, 1e-6f));
                if (db < -50.0f) db = -50.0f;
                if (db > 0.0f) db = 0.0f;
                g_s_shape[f * 9 + bi] = db * 0.02f + 1.0f;
            }
        }
        const float max_s_frame_max = block_reduce_max(l_max_fmx, s_red, tid, bdim);

        if (tid == 0) {
            dst->n_sframes = n_sframes;
            const float s_thresh = max_s_frame_max * 0.02f;
            float active_sq = 0.0f, post_peak = 0.0f;
            int active_cnt = 0;
            for (int f = 0; f < n_sframes - 1; ++f) {
                float sum_w = 0.0f;
                for (int bi = 0; bi < 9; ++bi) {
                    const float d = g_s_shape[(f + 1) * 9 + bi] - g_s_shape[f * 9 + bi];
                    sum_w += d * d * m->short_weights[bi];
                }
                const float flux_raw = sqrtf(sum_w + 1e-9f);
                const bool valid = (g_s_fmax[f] >= s_thresh && g_s_fmax[f + 1] >= s_thresh);
                if (valid) {
                    dst->onset_flux_seq[f] = flux_raw;
                    active_sq += flux_raw * flux_raw;
                    active_cnt++;
                    if (flux_raw > post_peak) post_peak = flux_raw;
                } else {
                    dst->onset_flux_seq[f] = 0.0f;
                }
            }
            dst->onset_post_flux_rms = (active_cnt > 0) ? sqrtf(active_sq / (float)active_cnt) : 0.0f;
            dst->onset_post_flux_peak = post_peak;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage E: Mid-Note 20ms Smoothness & 10ms 2nd-Diff Click Guard (loss.rs:1153-1321)
    // Use s_fft as shared temp for env20 / d2_env / d2_peak
    // ------------------------------------------------------------------------
    {
        float* s_env20 = (float*)s_fft;
        float* s_d2_env = s_env20 + 512;
        float* s_d2_pk = s_d2_env + 512;
        float* s_tmp = s_d2_pk + 512;

        const double gate_s = (double)s_f[5];
        const int hop_20 = (sr >= 50u) ? (int)(sr / 50u) : 1;
        int i0_20 = (int)llround(0.015 * (double)sr);
        if (i0_20 > wav_len) i0_20 = wav_len;
        int i1_20 = (last_aud_f > 0) ? ((last_aud_f + 1) * hop) : 0;
        if (i1_20 > wav_len) i1_20 = wav_len;
        const int gate_samp = (int)llround(gate_s * (double)sr);
        const int gate_knee_bin = (gate_samp >= i0_20) ? ((gate_samp - i0_20) / hop_20) : -10;

        const int warp = tid >> 5;
        const int lane = tid & 31;
        const int n_warps = bdim >> 5;
        const int n_20 = (i1_20 > i0_20) ? ((i1_20 - i0_20) / hop_20) : 0;
        const int n_20_cap = (n_20 > 512) ? 512 : n_20;
        const float inv_hop20 = 1.0f / (float)hop_20;
        for (int k = warp; k < n_20_cap; k += n_warps) {
            const int a = i0_20 + k * hop_20;
            float sq = 0.0f;
            for (int j = lane; j < hop_20; j += 32) {
                const float v = __ldg(&wav[a + j]);
                sq += v * v;
            }
            const float sum_sq = warp_reduce_sum(sq);
            if (lane == 0) {
                s_env20[k] = sqrtf(sum_sq * inv_hop20 + 1e-10f);
            }
        }

        const int hop_10 = (sr >= 400u) ? (int)(sr / 100u) : 4;
        const int d2_step = (int)llround((double)sr / 11025.0);
        const int d2_s = (d2_step > 1) ? d2_step : 1;
        const int n_10 = (i1_20 > i0_20 + hop_10 * 3) ? ((i1_20 - i0_20) / hop_10) : 0;
        const int n_10_cap = (n_10 > 512) ? 512 : n_10;
        for (int k = warp; k < n_10_cap; k += n_warps) {
            int a = i0_20 + k * hop_10;
            if (a < 2 * d2_s) a = 2 * d2_s;
            int b_end = a + hop_10;
            if (b_end > wav_len) b_end = wav_len;
            if (b_end <= a) {
                if (lane == 0) {
                    s_d2_env[k] = 0.0f;
                    s_d2_pk[k] = 0.0f;
                }
            } else {
                float sq = 0.0f, pk = 0.0f;
                for (int i = a + lane; i < b_end; i += 32) {
                    const float d2 = __ldg(&wav[i]) - 2.0f * __ldg(&wav[i - d2_s]) + __ldg(&wav[i - 2 * d2_s]);
                    sq += d2 * d2;
                    const float ad = fabsf(d2);
                    if (ad > pk) pk = ad;
                }
                const float sum_sq = warp_reduce_sum(sq);
                const float max_pk = warp_reduce_max(pk);
                if (lane == 0) {
                    s_d2_env[k] = sqrtf(sum_sq / (float)(b_end - a) + 1e-11f);
                    s_d2_pk[k] = max_pk;
                }
            }
        }
        __syncthreads();

        if (tid == 0) {
            float max_spike = 0.0f, max_step = 0.0f, mean_step = 0.0f;
            if (n_20_cap >= 3) {
                float max_e20 = 0.0f;
                for (int k = 0; k < n_20_cap; ++k) if (s_env20[k] > max_e20) max_e20 = s_env20[k];
                float p90 = dev_percentile_active(s_env20, n_20_cap, 90, 100, 0.05f, s_tmp);
                p90 = fmaxf(fmaxf(p90, max_e20 * 0.25f), 1e-6f);
                for (int i = 1; i < n_20_cap - 1; ++i) {
                    const float sp = fmaxf(s_env20[i] - 0.5f * (s_env20[i - 1] + s_env20[i + 1]), 0.0f) / p90;
                    if (sp > max_spike) max_spike = sp;
                }
                float step_sum = 0.0f;
                int step_cnt = 0;
                for (int i = 1; i < n_20_cap; ++i) {
                    if (gate_knee_bin >= 0 && (i == gate_knee_bin || i == gate_knee_bin + 1)) continue;
                    const float st = fabsf(s_env20[i] - s_env20[i - 1]) / p90;
                    if (st > max_step) max_step = st;
                    step_sum += st;
                    step_cnt += 1;
                }
                if (step_cnt > 0) mean_step = step_sum / (float)step_cnt;
            }

            float max_hf_burst = 0.0f, max_sample_click = 0.0f;
            if (n_10_cap >= 3) {
                const float d2_med = fmaxf(dev_percentile_active(s_d2_env, n_10_cap, 50, 100, 0.05f, s_tmp), 1e-6f);
                const float d2_p95 = fmaxf(dev_percentile_active(s_d2_env, n_10_cap, 95, 100, 0.05f, s_tmp), d2_med);
                if (d2_p95 > 1e-5f) {
                    for (int k = 1; k < n_10_cap - 1; ++k) {
                        const float nb = fmaxf(0.5f * (s_d2_env[k - 1] + s_d2_env[k + 1]), d2_med * 0.20f);
                        const float burst = fmaxf(s_d2_env[k] - nb, 0.0f) / d2_med;
                        if (burst > max_hf_burst) max_hf_burst = burst;
                    }
                }
                const float d2pk_med = fmaxf(dev_percentile_active(s_d2_pk, n_10_cap, 50, 100, 0.05f, s_tmp), 1e-6f);
                const float d2pk_p95 = fmaxf(dev_percentile_active(s_d2_pk, n_10_cap, 95, 100, 0.05f, s_tmp), d2pk_med);
                if (d2pk_p95 > 1e-5f) {
                    for (int k = 1; k < n_10_cap - 1; ++k) {
                        const float nb = fmaxf(0.5f * (s_d2_pk[k - 1] + s_d2_pk[k + 1]), d2pk_med * 0.20f);
                        const float cburst = fmaxf(s_d2_pk[k] - nb, 0.0f) / d2pk_med;
                        if (cburst > max_sample_click) max_sample_click = cburst;
                    }
                }
            }
            dst->max_interior_spike = max_spike;
            dst->max_interior_step = max_step;
            dst->mean_interior_step = mean_step;
            dst->max_interior_hf_burst = max_hf_burst;
            dst->max_interior_sample_click = max_sample_click;
        }
        __syncthreads();
    }

    // ------------------------------------------------------------------------
    // Stage F: AM-Flutter (8..25 Hz) & Single-Tick Vibrato (loss.rs:817-1029)
    // ------------------------------------------------------------------------
    {
        float* s_vbuf = (float*)s_fft;
        float* s_vmag = s_vbuf + RESID_FEAT_MAX_V_WIN; // 512-float slice (up to 512 bins; k_bins <= 250)
        float* s_f_inst = s_vmag + 512;
        int* s_f_idxs = (int*)(s_f_inst + 256);
        float* s_cents = s_f_inst + 512;
        float* s_vwork = s_cents + 256;
        float* s_vp2 = s_vwork + 256;

        // F1: AM-Flutter (linearly-detrended sustain+release envelope DFT)
        float am_mod_fast = 0.0f;
        if (last_aud_f >= sust_s0 + 8) {
            const int n_am = last_aud_f - sust_s0;
            if (tid == 0) {
                const double n_f = (double)n_am;
                const double mean_t = 0.5 * (n_f - 1.0);
                double sum_y = 0.0;
                for (int i = 0; i < n_am; ++i) sum_y += (double)s_norm_rms[sust_s0 + i];
                const double mean_y = sum_y / n_f;
                double num = 0.0, den = 0.0;
                for (int i = 0; i < n_am; ++i) {
                    const double dt = (double)i - mean_t;
                    num += dt * ((double)s_norm_rms[sust_s0 + i] - mean_y);
                    den += dt * dt;
                }
                const double slope = (den > 1e-12) ? (num / den) : 0.0;
                const double intercept = mean_y - slope * mean_t;
                const float w_den = (n_am > 1) ? (float)(n_am - 1) : 1.0f;
                for (int i = 0; i < n_am; ++i) {
                    const float detrended = (float)((double)s_norm_rms[sust_s0 + i] - (intercept + slope * (double)i));
                    const float w = (n_am > 1) ? (0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / w_den)) : 1.0f;
                    s_vwork[i] = detrended * w;
                }
            }
            __syncthreads();

            const int n_abins = n_am / 2 + 1;
            const float a_df = (float)RESID_PAL_FPS / (float)n_am;
            float l_a2 = 0.0f;
            if (tid < n_abins) {
                const float af = (float)tid * a_df;
                if (af >= 8.0f && af <= 25.0f) {
                    const float ang_base = -2.0f * 3.14159265358979323846f * (float)tid / (float)n_am;
                    float re = 0.0f, im = 0.0f;
                    for (int i = 0; i < n_am; ++i) {
                        float s, c;
                        __sincosf(ang_base * (float)i, &s, &c);
                        const float x = s_vwork[i];
                        re += x * c;
                        im += x * s;
                    }
                    l_a2 = re * re + im * im;
                }
            }
            const float sum_a2 = block_reduce_sum(l_a2, s_red, tid, bdim);
            if (tid == 0) {
                am_mod_fast = fminf(sqrtf(sum_a2 * 2.0f) / fmaxf((float)n_am * 0.612f, 1.0f), 1.0f);
            }
        }
        if (tid == 0) dst->am_mod_fast = am_mod_fast;
        __syncthreads();

        // F2: Single-Tick Vibrato (across all audible frames incl. release tail & short notes)
        const int pitch_s0 = s_i[13];
        int vib_s0 = att_end + 2;
        if (vib_s0 < pitch_s0) vib_s0 = pitch_s0;

        float sust_vib_cents = 0.0f, max_win_vib_cents = 0.0f, late_vib_cents = 0.0f;
        float fast_vib_cents = 0.0f, vib_rate_hz = 0.0f, p95_pitch_dev_cents = 0.0f;

        float best_h_raw = 0.0f;
        for (int h_i = 0; h_i < 5; ++h_i) {
            const float fh = (float)(h_i + 1) * f0_f32;
            if (fh >= 190.0f && fh <= 3600.0f && m->harm_b0[h_i] >= 0) {
                const float v = s_f[14 + h_i];
                if (v > best_h_raw) best_h_raw = v;
            }
        }
        int v_target_idx = -1;
        if (best_h_raw > 0.0f) {
            const float thresh = best_h_raw * 0.25f;
            for (int h_i = 0; h_i < 5; ++h_i) {
                const float fh = (float)(h_i + 1) * f0_f32;
                if (fh >= 190.0f && fh <= 3600.0f && m->harm_b0[h_i] >= 0 && s_f[14 + h_i] >= thresh) {
                    v_target_idx = h_i;
                    break;
                }
            }
        }
        if (v_target_idx < 0) {
            const int order[5] = {0, 2, 1, 4, 3};
            v_target_idx = 0;
            for (int oi = 0; oi < 5; ++oi) {
                const int h_i = order[oi];
                const float fh = (float)(h_i + 1) * f0_f32;
                if (fh >= 190.0f && fh <= 3600.0f) {
                    v_target_idx = h_i;
                    break;
                }
            }
        }
        const int v_lo_b = m->v_lo_b[v_target_idx];
        const int v_hi_b = m->v_hi_b[v_target_idx];

        if (m->vib_valid != 0 && n_frames >= pitch_s0 + 6 && v_hi_b > v_lo_b + 1) {
            const int v_win = m->v_win;
            const int v_fft_len = m->v_fft_len;
            const int b_start = (v_lo_b > 0) ? (v_lo_b - 1) : 0;
            const int b_end = (v_hi_b + 1 <= v_fft_len / 2) ? (v_hi_b + 1) : (v_fft_len / 2);
            const int k_bins = b_end - b_start + 1;
            const double df_v = (double)sr / (double)v_fft_len;
            const float min_pk_scale = 0.12f * 0.353553f * (float)v_win;

            if (tid == 0) s_i[20] = 0; // n_fi
            __syncthreads();

            for (int f = pitch_s0; f < n_frames; ++f) {
                if (s_norm_rms[f] < 0.04f) continue;
                int s0 = f * hop - ((v_win - hop) >> 1);
                if (s0 < 0) s0 = 0;
                if (s0 + v_win > wav_len) break;

                float lsq_j = 0.0f;
                for (int j = tid; j < v_win; j += bdim) {
                    const float v = __ldg(&wav[s0 + j]);
                    lsq_j += v * v;
                    s_vbuf[j] = v * __ldg(&m->v_hann[j]);
                }
                const float lsq_sum = block_reduce_sum(lsq_j, s_red, tid, bdim);
                if (tid == 0) s_f[19] = fmaxf(sqrtf(lsq_sum / (float)v_win), 1e-9f);
                __syncthreads();

                for (int kb = tid; kb < k_bins; kb += bdim) {
                    const int b = b_start + kb;
                    const float w = 2.0f * 3.14159265358979323846f * (float)b / (float)v_fft_len;
                    float sw, cw;
                    __sincosf(w, &sw, &cw);
                    const float coeff = 2.0f * cw;
                    float s1 = 0.0f, s2 = 0.0f;
                    for (int j = 0; j < v_win; ++j) {
                        const float s0 = s_vbuf[j] + coeff * s1 - s2;
                        s2 = s1;
                        s1 = s0;
                    }
                    const float re = s1 - s2 * cw;
                    const float im = s2 * sw;
                    s_vmag[kb] = sqrtf(re * re + im * im);
                }
                __syncthreads();

                if (tid == 0) {
                    int pk_kb = v_lo_b - b_start;
                    float pk_val = -1.0f;
                    for (int kb = (v_lo_b - b_start); kb <= (v_hi_b - b_start); ++kb) {
                        if (s_vmag[kb] > pk_val) {
                            pk_val = s_vmag[kb];
                            pk_kb = kb;
                        }
                    }
                    const int pk_abs = b_start + pk_kb;
                    const bool is_interior = (pk_abs > v_lo_b)
                        && (pk_abs < v_hi_b)
                        && (pk_kb > 0)
                        && (pk_kb + 1 < k_bins)
                        && (pk_val > s_vmag[pk_kb - 1])
                        && (pk_val > s_vmag[pk_kb + 1]);
                    if (is_interior && pk_val >= min_pk_scale * s_f[19]) {
                        const float ym1 = logf(fmaxf(s_vmag[pk_kb - 1], 1e-7f));
                        const float y0  = logf(fmaxf(pk_val, 1e-7f));
                        const float yp1 = logf(fmaxf(s_vmag[pk_kb + 1], 1e-7f));
                        const float denom = ym1 - 2.0f * y0 + yp1;
                        float delta = 0.0f;
                        if (fabsf(denom) > 1e-6f) {
                            delta = 0.5f * (ym1 - yp1) / denom;
                            if (delta < -0.5f) delta = -0.5f;
                            if (delta > 0.5f) delta = 0.5f;
                        }
                        const int idx = s_i[20];
                        if (idx < 256) {
                            s_f_inst[idx] = (float)(((double)pk_abs + (double)delta) * df_v);
                            s_f_idxs[idx] = f;
                            s_i[20] = idx + 1;
                        }
                    }
                }
                __syncthreads();
            }

            const int n_fi = s_i[20];
            if (n_fi >= 6) {
                if (tid == 0) {
                    for (int i = 0; i < n_fi; ++i) s_vwork[i] = s_f_inst[i];
                    for (int i = 1; i < n_fi; ++i) {
                        float k = s_vwork[i];
                        int j = i - 1;
                        while (j >= 0 && s_vwork[j] > k) { s_vwork[j + 1] = s_vwork[j]; --j; }
                        s_vwork[j + 1] = k;
                    }
                    const float f_med = (n_fi & 1)
                        ? s_vwork[n_fi / 2]
                        : 0.5f * (s_vwork[n_fi / 2 - 1] + s_vwork[n_fi / 2]);
                    s_f[24] = f_med;
                    if (f_med > 50.0f) {
                        for (int i = 0; i < n_fi; ++i) {
                            const float ct = 1200.0f * log2f(fmaxf(s_f_inst[i] / f_med, 1e-3f));
                            s_cents[i] = ct;
                            s_vwork[i] = fabsf(ct);
                        }
                        for (int i = 1; i < n_fi; ++i) {
                            float k = s_vwork[i];
                            int j = i - 1;
                            while (j >= 0 && s_vwork[j] > k) { s_vwork[j + 1] = s_vwork[j]; --j; }
                            s_vwork[j + 1] = k;
                        }
                        s_f[25] = fminf(s_vwork[((n_fi - 1) * 95) / 100], 60.0f);
                        int vib_off = n_fi;
                        for (int i = 0; i < n_fi; ++i) {
                            if (s_f_idxs[i] >= vib_s0) { vib_off = i; break; }
                        }
                        s_i[21] = vib_off;
                    }
                }
                __syncthreads();

                const float f_med = s_f[24];
                if (f_med > 50.0f) {
                    p95_pitch_dev_cents = s_f[25];
                    const int vib_off = s_i[21];
                    const int vib_len = n_fi - vib_off;
                    if (vib_len >= 8) {
                        dev_measure_vib_bands(
                            s_cents + vib_off, vib_len, s_vwork, s_vp2, s_red, tid, bdim,
                            &sust_vib_cents, &fast_vib_cents, &vib_rate_hz
                        );
                        const int half_off = vib_len / 2;
                        if (vib_len - half_off >= 6) {
                            float dum_f, dum_r;
                            dev_measure_vib_bands(
                                s_cents + vib_off + half_off, vib_len - half_off, s_vwork, s_vp2, s_red, tid, bdim,
                                &late_vib_cents, &dum_f, &dum_r
                            );
                        } else {
                            late_vib_cents = sust_vib_cents;
                        }
                        const int win_w = (12 < vib_len) ? 12 : vib_len;
                        max_win_vib_cents = sust_vib_cents;
                        if (vib_len >= win_w) {
                            // Evaluate all sliding windows in parallel (1 thread per window position, 0 loop barriers!)
                            const int n_steps = (vib_len - win_w) / 2 + 1;
                            const bool has_tail = (vib_len > win_w && ((vib_len - win_w) & 1) != 0);
                            const int n_wins = n_steps + (has_tail ? 1 : 0);
                            float l_max_wv = 0.0f;
                            if (tid < n_wins && win_w >= 6) {
                                const int pos = (tid < n_steps) ? (tid * 2) : (vib_len - win_w);
                                const float* c_sl = s_cents + vib_off + pos;
                                float sum_c = 0.0f;
                                for (int i = 0; i < win_w; ++i) sum_c += c_sl[i];
                                const float mean_c = sum_c / (float)win_w;
                                const float denom = (float)(win_w - 1);
                                const float c_df = (float)RESID_PAL_FPS / (float)win_w;
                                const int wb_n = win_w / 2 + 1;
                                float sum_slow2 = 0.0f;
                                for (int b = 1; b < wb_n; ++b) {
                                    const float cf = (float)b * c_df;
                                    if (cf >= 1.8f && cf <= 9.0f) {
                                        const float ang_base = -2.0f * 3.14159265358979323846f * (float)b / (float)win_w;
                                        float re = 0.0f, im = 0.0f;
                                        for (int i = 0; i < win_w; ++i) {
                                            const float w = 0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / denom);
                                            const float x = (c_sl[i] - mean_c) * w;
                                            float s, c;
                                            __sincosf(ang_base * (float)i, &s, &c);
                                            re += x * c;
                                            im += x * s;
                                        }
                                        sum_slow2 += re * re + im * im;
                                    }
                                }
                                const float norm_d = fmaxf((float)win_w * 0.612f, 1.0f);
                                l_max_wv = fminf(sqrtf(sum_slow2 * 2.0f) / norm_d, 60.0f);
                            }
                            const float win_max = block_reduce_max(l_max_wv, s_red, tid, bdim);
                            if (win_max > max_win_vib_cents) max_win_vib_cents = win_max;
                        }
                    }
                }
            }
        }

        if (tid == 0) {
            dst->sust_vib_cents = sust_vib_cents;
            dst->max_win_vib_cents = max_win_vib_cents;
            dst->late_vib_cents = late_vib_cents;
            dst->fast_vib_cents = fast_vib_cents;
            dst->vib_rate_hz = vib_rate_hz;
            dst->p95_pitch_dev_cents = p95_pitch_dev_cents;
        }
        __syncthreads();

        // Stage G: Time-Domain Pitch Periodicity (Normalized Zero-Mean ACF at T0 = sr / f0)
        const double acf_gate_s = (double)s_f[5];
        int e_acf_s0 = (int)llround(0.020 * (double)sr);
        if (e_acf_s0 > wav_len) e_acf_s0 = wav_len;
        int e_acf_s1 = (int)llround(fmax(fmin(acf_gate_s - 0.01, 0.140), 0.040) * (double)sr);
        if (e_acf_s1 > wav_len) e_acf_s1 = wav_len;
        if (e_acf_s1 > e_acf_s0 + 6144) e_acf_s1 = e_acf_s0 + 6144;
        const float early_acf = dev_compute_acf_window(
            wav, wav_len, e_acf_s0, e_acf_s1, sr, (double)f0_f32, (float*)s_fft, s_red, tid, bdim
        );

        int su_acf_s1 = (int)llround(acf_gate_s * (double)sr);
        if (su_acf_s1 > wav_len) su_acf_s1 = wav_len;
        const int min_su_len_a = (int)llround(0.060 * (double)sr);
        const int min_su_len_b = (int)ceil(3.0 * (double)sr / fmax((double)f0_f32, 40.0)) + 64;
        const int min_su_len = (min_su_len_a > min_su_len_b) ? min_su_len_a : min_su_len_b;
        int su_acf_s0 = sust_s0 * hop;
        const int su_floor = (su_acf_s1 > min_su_len) ? (su_acf_s1 - min_su_len) : 0;
        if (su_acf_s0 > su_floor) su_acf_s0 = su_floor;
        const int e_cap = (e_acf_s0 < su_acf_s1) ? e_acf_s0 : su_acf_s1;
        if (su_acf_s0 < e_cap) su_acf_s0 = e_cap;
        const int su_acf_s1_cap = (su_acf_s1 < su_acf_s0 + 6144) ? su_acf_s1 : (su_acf_s0 + 6144);
        const float sust_acf = dev_compute_acf_window(
            wav, wav_len, su_acf_s0, su_acf_s1_cap, sr, (double)f0_f32, (float*)s_fft, s_red, tid, bdim
        );
        if (tid == 0) {
            dst->early_acf = early_acf;
            dst->sust_acf = sust_acf;
        }
        __syncthreads();

        // --------------------------------------------------------------------
        // Stage H: Non-overlapping 1-Tick (20 ms) Spectral Alternation (50..6000 Hz)
        // --------------------------------------------------------------------
        float tick_spec_flux = 0.0f;
        if (hop <= 2048 && last_aud_f > att_end + 1) {
            int t_fft = 1024;
            while (t_fft < hop * 2 && t_fft < 2048) t_fft <<= 1;
            const double df_t = (double)sr / (double)t_fft;
            int t_k0 = (int)ceil(50.0 / df_t);
            if (t_k0 < 1) t_k0 = 1;
            const int max_half = (t_fft >> 1) - 1;
            if (t_k0 > max_half) t_k0 = max_half;
            int t_k1 = (int)floor(6000.0 / df_t);
            if (t_k1 < t_k0) t_k1 = t_k0;
            if (t_k1 > max_half) t_k1 = max_half;
            const int k_cnt = t_k1 - t_k0 + 1;

            if (k_cnt >= 2 && k_cnt <= 512) {
                float* s_upper = (float*)(&s_fft[2048]);
                float* s_t_win = s_upper;                       // 2048 floats
                float* s_prev  = s_upper + 2048;                // 512 floats
                float* s_m0    = s_upper + 2048 + 512;          // 512 floats
                float* s_m1    = s_upper + 2048 + 1024;         // 512 floats
                int*   s_val_f = (int*)(s_upper + 2048 + 1536); // 256 ints

                const float w_den = (hop > 1) ? (float)(hop - 1) : 1.0f;
                for (int i = tid; i < hop; i += bdim) {
                    s_t_win[i] = (hop > 1)
                        ? (0.5f - 0.5f * cosf(2.0f * 3.14159265358979323846f * (float)i / w_den))
                        : 1.0f;
                }
                if (tid == 0) {
                    const int aud_end = (last_aud_f < n_frames) ? last_aud_f : n_frames;
                    int nv = 0;
                    for (int f = att_end; f < aud_end; ++f) {
                        if (f != gate_f && s_norm_rms[f] >= 0.12f && f * hop + hop <= wav_len) {
                            s_val_f[nv++] = f;
                        }
                    }
                    s_i[22] = nv;
                }
                __syncthreads();

                const int n_val = s_i[22];
                if (n_val >= 2) {
                    float sum_d = 0.0f;
                    float sum_d2 = 0.0f;
                    int cnt_p = 0;
                    int prev_f = -10;
                    bool prev_ok = false;

                    for (int vi = 0; vi < n_val; vi += 2) {
                        const int f0_i = s_val_f[vi];
                        const bool has_f1 = (vi + 1 < n_val);
                        const int f1_i = has_f1 ? s_val_f[vi + 1] : 0;
                        const int base0 = f0_i * hop;
                        const int base1 = f1_i * hop;

                        for (int i = tid; i < t_fft; i += bdim) {
                            if (i < hop) {
                                const float w = s_t_win[i];
                                const float x0 = __ldg(&wav[base0 + i]) * w;
                                const float x1 = has_f1 ? (__ldg(&wav[base1 + i]) * w) : 0.0f;
                                s_fft[i] = c_make(x0, x1);
                            } else {
                                s_fft[i] = c_make(0.0f, 0.0f);
                            }
                        }
                        __syncthreads();

                        smem_fft_radix2(s_fft, t_fft, +1, tid, bdim);

                        float l_sq0 = 0.0f, l_sq1 = 0.0f;
                        for (int ki = tid; ki < k_cnt; ki += bdim) {
                            const int k = t_k0 + ki;
                            const float2 a = s_fft[k];
                            const float2 b = s_fft[t_fft - k];
                            const float x0_re = 0.5f * (a.x + b.x);
                            const float x0_im = 0.5f * (a.y - b.y);
                            const float m0 = sqrtf(x0_re * x0_re + x0_im * x0_im);
                            s_m0[ki] = m0;
                            l_sq0 += m0 * m0;
                            if (has_f1) {
                                const float x1_re = 0.5f * (a.y + b.y);
                                const float x1_im = 0.5f * (b.x - a.x);
                                const float m1 = sqrtf(x1_re * x1_re + x1_im * x1_im);
                                s_m1[ki] = m1;
                                l_sq1 += m1 * m1;
                            }
                        }
                        float sq0, sq1, dum_m;
                        block_reduce_sum2_max1(l_sq0, l_sq1, 0.0f, s_red, tid, bdim, &sq0, &sq1, &dum_m);

                        const float nrm0 = sqrtf(sq0);
                        const float nrm1 = sqrtf(sq1);
                        const bool ok0 = (nrm0 > 1e-7f);
                        const bool ok1 = (has_f1 && nrm1 > 1e-7f);
                        const float inv0 = ok0 ? (1.0f / nrm0) : 0.0f;
                        const float inv1 = ok1 ? (1.0f / nrm1) : 0.0f;

                        const bool pair_prev_0 = (vi > 0 && f0_i == prev_f + 1 && prev_ok && ok0);
                        const bool pair_0_1    = (has_f1 && f1_i == f0_i + 1 && ok0 && ok1);

                        float l_d2_prev0 = 0.0f, l_d2_01 = 0.0f;
                        for (int ki = tid; ki < k_cnt; ki += bdim) {
                            const float u0 = s_m0[ki] * inv0;
                            if (pair_prev_0) {
                                const float d = u0 - s_prev[ki];
                                l_d2_prev0 += d * d;
                            }
                            if (has_f1) {
                                const float u1 = s_m1[ki] * inv1;
                                if (pair_0_1) {
                                    const float d = u1 - u0;
                                    l_d2_01 += d * d;
                                }
                                s_prev[ki] = u1;
                            } else {
                                s_prev[ki] = u0;
                            }
                        }
                        if (pair_prev_0 || pair_0_1) {
                            float d2_p0, d2_01;
                            block_reduce_sum2_max1(l_d2_prev0, l_d2_01, 0.0f, s_red, tid, bdim, &d2_p0, &d2_01, &dum_m);
                            if (pair_prev_0) {
                                sum_d += sqrtf(d2_p0);
                                sum_d2 += d2_p0;
                                ++cnt_p;
                            }
                            if (pair_0_1) {
                                sum_d += sqrtf(d2_01);
                                sum_d2 += d2_01;
                                ++cnt_p;
                            }
                        } else {
                            __syncthreads();
                        }
                        prev_f = has_f1 ? f1_i : f0_i;
                        prev_ok = has_f1 ? ok1 : ok0;
                    }
                    if (cnt_p > 0) {
                        const float c_f = (float)cnt_p;
                        tick_spec_flux = 0.4f * (sum_d / c_f) + 0.6f * sqrtf(sum_d2 / c_f);
                    }
                }
            }
        }
        if (tid == 0) {
            dst->tick_spec_flux = tick_spec_flux;
        }
    }
}

struct MixSpecGpu {
    uint32_t layer_idx;
    uint32_t fixed_idx;
    float layer_gain;
    float inv_gain;
    float fixed_peak;
};

// Matches shared_opt::mix_fixed_and_layer_vol in VRAM so Cross-SID screening & joint SA
// can evaluate many (layer, vol) combinations without D2H waveform copies or CPU FFTs.
extern "C" __global__ void resid_fp_mix_layers_batch(
    const float* __restrict__ layer_wavs,
    const float* __restrict__ layer_eps,
    const float* __restrict__ fixed_wavs,
    const MixSpecGpu* __restrict__ specs,
    float* __restrict__ out_mixed,
    float* __restrict__ out_eps,
    int n_mixes,
    int n_out,
    int n_fixed,
    int fixed_stride
) {
    const int m = (int)blockIdx.x;
    if (m >= n_mixes) return;
    const int tid = (int)threadIdx.x;
    const int bdim = (int)blockDim.x;

    const MixSpecGpu sp = specs[m];
    const float* __restrict__ layer_ptr = layer_wavs + (size_t)sp.layer_idx * (size_t)n_out;
    const float* __restrict__ fixed_ptr = fixed_wavs + (size_t)sp.fixed_idx * (size_t)fixed_stride;
    float* __restrict__ dst = out_mixed + (size_t)m * (size_t)n_out;

    float local_peak = 0.0f;
    for (int i = tid; i < n_out; i += bdim) {
        const float fv = (i < n_fixed) ? __ldg(&fixed_ptr[i]) : 0.0f;
        const float lv = __ldg(&layer_ptr[i]);
        const float v = (fv + sp.layer_gain * lv) * sp.inv_gain;
        dst[i] = v;
        const float av = fabsf(v);
        if (av > local_peak) local_peak = av;
    }

    __shared__ float s_red[64];
    const float peak = block_reduce_max(local_peak, s_red, tid, bdim);
    if (peak > 1.0f) {
        const float inv_p = 1.0f / peak;
        for (int i = tid; i < n_out; i += bdim) {
            dst[i] *= inv_p;
        }
    }
    if (tid == 0) {
        out_eps[m] = fmaxf(sp.fixed_peak, layer_eps[sp.layer_idx]);
    }
}
