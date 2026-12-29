#pragma once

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

__device__ __forceinline__ void sync_mem() {
    asm volatile("" ::: "memory");
    __syncthreads();
    asm volatile("" ::: "memory");
}

__device__ __forceinline__ float block_reduce_sum(float val, float* s_red, int tid, int bdim) {
    val = warp_reduce_sum(val);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[warp] = val;
    }
    sync_mem();
    if (warp == 0) {
        float v = (lane < n_warps) ? s_red[lane] : 0.0f;
        v = warp_reduce_sum(v);
        if (lane == 0) s_red[32] = v;
    }
    sync_mem();
    const float res = *(volatile float*)&s_red[32];
    sync_mem();
    return res;
}

__device__ __forceinline__ float block_reduce_max(float val, float* s_red, int tid, int bdim) {
    val = warp_reduce_max(val);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[warp] = val;
    }
    sync_mem();
    if (warp == 0) {
        float v = (lane < n_warps) ? s_red[lane] : -3.402823466e+38f;
        v = warp_reduce_max(v);
        if (lane == 0) s_red[32] = v;
    }
    sync_mem();
    const float res = *(volatile float*)&s_red[32];
    sync_mem();
    return res;
}

// Batched 6-value block sum reduction (requires bdim <= 256 / n_warps <= 8): 2 __syncthreads() instead of 54!
__device__ __forceinline__ void block_reduce_sum6(
    float v0, float v1, float v2, float v3, float v4, float v5,
    float* s_red, int tid, int bdim,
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
    sync_mem();
    if (tid < 6) {
        float s = 0.0f;
        for (int w = 0; w < n_warps; ++w) {
            s += s_red[tid * 8 + w];
        }
        s_red[64 + tid] = s;
    }
    sync_mem();
    *o0 = *(volatile float*)&s_red[64 + 0];
    *o1 = *(volatile float*)&s_red[64 + 1];
    *o2 = *(volatile float*)&s_red[64 + 2];
    *o3 = *(volatile float*)&s_red[64 + 3];
    *o4 = *(volatile float*)&s_red[64 + 4];
    *o5 = *(volatile float*)&s_red[64 + 5];
    sync_mem();
}

// Batched 2-sum + 1-max block reduction (requires bdim <= 256 / n_warps <= 8): 2 __syncthreads() instead of 6!
__device__ __forceinline__ void block_reduce_sum2_max1(
    float sum0, float sum1, float max0,
    float* s_red, int tid, int bdim,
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
    sync_mem();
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
    sync_mem();
    *o_sum0 = *(volatile float*)&s_red[64 + 0];
    *o_sum1 = *(volatile float*)&s_red[64 + 1];
    *o_max0 = *(volatile float*)&s_red[64 + 2];
    sync_mem();
}

__device__ __forceinline__ void block_reduce_max2(
    float m0, float m1,
    float* s_red, int tid, int bdim,
    float* o_m0, float* o_m1
) {
    m0 = warp_reduce_max(m0);
    m1 = warp_reduce_max(m1);
    const int lane = tid & 31;
    const int warp = tid >> 5;
    const int n_warps = bdim >> 5;
    if (lane == 0) {
        s_red[0 * 8 + warp] = m0;
        s_red[1 * 8 + warp] = m1;
    }
    sync_mem();
    if (tid < 2) {
        float mx = -3.402823466e+38f;
        for (int w = 0; w < n_warps; ++w) {
            mx = fmaxf(mx, s_red[tid * 8 + w]);
        }
        s_red[64 + tid] = mx;
    }
    sync_mem();
    *o_m0 = *(volatile float*)&s_red[64 + 0];
    *o_m1 = *(volatile float*)&s_red[64 + 1];
    sync_mem();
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
    const float* cents_sl,
    int len,
    float* s_vwork,   // >= 256 floats
    float* s_vp2,     // >= 129 floats
    float* s_red,     // 256 floats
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
    sync_mem();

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
    sync_mem();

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
        const float slow_c = fminf(sqrtf(sum_slow2 * 2.0f) / norm_d, 240.0f);
        const float fast_c = fminf(sqrtf(sum_fast2 * 2.0f) / norm_d, 240.0f);
        const float tot_c = fminf(sqrtf(sum_all2 * 2.0f) / norm_d, 240.0f);
        const float rate = (tot_c >= 4.0f && sum_all2 > 1e-12f) ? (weighted_f / sum_all2) : 0.0f;
        s_red[0] = slow_c;
        s_red[1] = fast_c;
        s_red[2] = rate;
    }
    sync_mem();
    *out_slow = *(volatile float*)&s_red[0];
    *out_fast = *(volatile float*)&s_red[1];
    *out_rate = *(volatile float*)&s_red[2];
    sync_mem();
}

__device__ float dev_compute_acf_window(
    const float* __restrict__ wav,
    int wav_len,
    int w0,
    int w1,
    uint32_t sr,
    float f0,
    float* s_x,   // >= 6144 floats (in s_fft)
    float* s_red, // >= 64 floats
    int tid,
    int bdim
) {
    int end = (w1 < wav_len) ? w1 : wav_len;
    if (f0 < 40.0f || end <= w0 + 64) return 0.0f;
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

    const float t0 = (float)sr / f0;
    int l0 = (int)llroundf(t0 * 0.94f);
    if (l0 < 4) l0 = 4;
    int l1 = (int)llroundf(t0 * 1.06f);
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
    sync_mem();
    const float res = *(volatile float*)&s_red[32];
    sync_mem();
    return res;
}

__device__ float dev_compute_tick_spec_flux(
    const float* __restrict__ wav,
    int wav_len,
    uint32_t sr,
    int hop,
    int att_end,
    int gate_f,
    int last_aud_f,
    int n_frames,
    const float* s_norm_rms,
    float* g_t_win,
    float2* s_fft,
    float* s_prev,
    float* s_m0,
    float* s_m1,
    int* s_val_f,
    float* s_red,
    int32_t* s_i,
    int tid,
    int bdim
) {
    float tick_spec_flux = 0.0f;
    if (hop <= 2048 && last_aud_f > att_end + 1) {
        int t_fft = 1024;
        while (t_fft < hop * 2 && t_fft < 2048) t_fft <<= 1;
        const float inv_df_t = (float)t_fft / (float)sr;
        int t_k0 = (int)ceilf(50.0f * inv_df_t);
        if (t_k0 < 1) t_k0 = 1;
        const int max_half = (t_fft >> 1) - 1;
        if (t_k0 > max_half) t_k0 = max_half;
        int t_k1 = (int)floorf(6000.0f * inv_df_t);
        if (t_k1 < t_k0) t_k1 = t_k0;
        if (t_k1 > max_half) t_k1 = max_half;
        const int k_cnt = t_k1 - t_k0 + 1;

        if (k_cnt >= 2 && k_cnt <= 512) {
            const float w_den = (hop > 1) ? (float)(hop - 1) : 1.0f;
            for (int i = tid; i < hop; i += bdim) {
                g_t_win[i] = (hop > 1)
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
            sync_mem();

            const int n_val = *(volatile int32_t*)&s_i[22];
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
                            const float w = g_t_win[i];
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
    return tick_spec_flux;
}
