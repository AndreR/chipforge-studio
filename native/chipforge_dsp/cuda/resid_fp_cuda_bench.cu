#include "resid_fp_batch.cu"
#include "resid_fp_cpu_ref.hpp"

#include <cuda_runtime.h>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

#define CUDA_CHECK(call)                                                                           \
    do {                                                                                           \
        cudaError_t err__ = (call);                                                                \
        if (err__ != cudaSuccess) {                                                                \
            fprintf(stderr, "CUDA error %s:%d: %s\n", __FILE__, __LINE__,                          \
                    cudaGetErrorString(err__));                                                    \
            std::exit(1);                                                                          \
        }                                                                                          \
    } while (0)

struct ParityStats {
    float max_abs_err;
    double rmse;
    float max_cpu_abs;
    int mismatch_count_1e5;
};

static ParityStats compare_buffers(const float* gpu, const float* cpu, int n) {
    ParityStats st{0.0f, 0.0, 0.0f, 0};
    double sq_sum = 0.0;
    for (int i = 0; i < n; ++i) {
        float d = std::fabs(gpu[i] - cpu[i]);
        if (d > st.max_abs_err) st.max_abs_err = d;
        if (std::fabs(cpu[i]) > st.max_cpu_abs) st.max_cpu_abs = std::fabs(cpu[i]);
        if (d > 1e-5f) st.mismatch_count_1e5++;
        sq_sum += (double)d * (double)d;
    }
    st.rmse = std::sqrt(sq_sum / std::max(1, n));
    return st;
}

static void fill_test_note(
    int kind,
    int n_frames,
    uint8_t* ctrl,
    uint16_t* freq,
    uint16_t* pw,
    uint8_t* ad,
    uint8_t* sr,
    uint8_t* cut,
    uint8_t* res,
    uint8_t* fmode,
    uint8_t& flags,
    float& rm_ratio
) {
    // C4 freq word in PAL GT2 table: index 36 = 0x08B4 (2228) -> ~261.6 Hz
    const uint16_t c4_freq = 0x08B4;
    rm_ratio = 1.498f;
    for (int f = 0; f < n_frames; ++f) {
        uint8_t gate = (f < (n_frames - 23)) ? 0x01u : 0x00u;
        freq[f] = c4_freq;
        pw[f] = 0x0580;
        ad[f] = 0x09;
        sr[f] = 0x88;
        cut[f] = 0x48;
        res[f] = 0x02;
        fmode[f] = 0x91;

        if (kind == 0) {
            // C4 0x41 Pulse, 8580 unfiltered
            ctrl[f] = (uint8_t)(0x40u | gate);
            pw[f] = (uint16_t)(0x0580 + ((f * 16) & 0x03FF));
            flags = 0x00u;
        } else if (kind == 1) {
            // C4 0x21 Sawtooth, 8580 LP filter sweep
            ctrl[f] = (uint8_t)(0x20u | gate);
            cut[f] = (uint8_t)std::min(240, 0x30 + f * 2);
            res[f] = 6;
            fmode[f] = 0x91;
            flags = RESID_FLAG_VOICE_FILTERED;
        } else if (kind == 2) {
            // C4 0x57 Pulse+Tri + Hard-Sync + Ringmod, 8580 BP+LP
            ctrl[f] = (uint8_t)(0x56u | gate);
            pw[f] = 0x0480;
            ad[f] = 0x0A;
            sr[f] = 0x48;
            cut[f] = (uint8_t)(0x60 + ((f < 30) ? f : 30));
            res[f] = 10;
            fmode[f] = 0xB1;
            rm_ratio = 1.498f;
            flags = RESID_FLAG_VOICE_FILTERED;
        } else if (kind == 3) {
            // Test-bit f0 + Noise attack -> Pulse+Saw, trim_test_f0
            if (f == 0) ctrl[f] = 0x09u;
            else if (f < 4) ctrl[f] = 0x81u;
            else ctrl[f] = (uint8_t)(0x60u | gate);
            ad[f] = 0x18;
            sr[f] = 0xA6;
            cut[f] = 0x50;
            res[f] = 4;
            fmode[f] = 0x91;
            flags = RESID_FLAG_VOICE_FILTERED | RESID_FLAG_TRIM_TEST_F0;
        } else if (kind == 4) {
            // 6581 Pulse + Saw, high-Q resonant LP + peak_norm
            ctrl[f] = (uint8_t)(((f < 2) ? 0x40u : 0x20u) | gate);
            pw[f] = 0x0400;
            ad[f] = 0x07;
            sr[f] = 0x96;
            cut[f] = (uint8_t)std::max(0x34, 0xC0 - f * 2);
            res[f] = 12;
            fmode[f] = 0x91;
            flags = RESID_FLAG_VOICE_FILTERED | RESID_FLAG_IS_6581 | RESID_FLAG_PEAK_NORM;
        } else {
            // 6581 Sync+Ringmod
            ctrl[f] = (uint8_t)(0x16u | gate);
            cut[f] = 0x70;
            res[f] = 8;
            fmode[f] = 0xC1; // HP
            rm_ratio = 2.01f;
            flags = RESID_FLAG_VOICE_FILTERED | RESID_FLAG_IS_6581;
        }
    }
}

static bool run_parity_suite(const ChipTablesGpu* d_t8580, const ChipTablesGpu* d_t6581,
                             const ChipTablesGpu& h_t8580, const ChipTablesGpu& h_t6581) {
    printf("=== Parity Verification (GPU vs CPU Reference) ===\n");
    struct TestCase {
        const char* name;
        int kind;
        uint32_t sr;
        int aa;
    };
    const TestCase cases[] = {
        { "8580 C4 0x41 Pulse (unfiltered, 48kHz 4xAA)",       0, 48000, 1 },
        { "8580 C4 0x21 Saw LP sweep (48kHz 4xAA)",            1, 48000, 1 },
        { "8580 C4 0x57 Sync+Ringmod BP+LP (48kHz 4xAA)",      2, 48000, 1 },
        { "8580 Test+Noise+PS trim_f0 (22050Hz, no AA)",       3, 22050, 0 },
        { "6581 C4 Pulse+Saw Res12 LP peak_norm (48kHz 4xAA)", 4, 48000, 1 },
        { "6581 C4 0x17 Sync+Ringmod HP (48kHz 4xAA)",         5, 48000, 1 },
    };

    bool all_ok = true;
    const int batch_n = 6;
    const int max_frames = 73;

    for (int c = 0; c < batch_n; ++c) {
        const auto& tc = cases[c];
        const double eff_fps = RESID_PAL_FPS;
        const int spf = std::max(16, (int)std::llround((double)tc.sr / eff_fps));
        const int n_out = (tc.sr == 48000) ? 69600 : (max_frames * spf);

        std::vector<uint8_t> ctrl(max_frames), ad(max_frames), sr(max_frames), cut(max_frames), res(max_frames), fmode(max_frames);
        std::vector<uint16_t> freq(max_frames), pw(max_frames);
        uint8_t flags = 0;
        float rm_ratio = 1.498f;
        fill_test_note(tc.kind, max_frames, ctrl.data(), freq.data(), pw.data(),
                       ad.data(), sr.data(), cut.data(), res.data(), fmode.data(), flags, rm_ratio);

        const ChipTablesGpu& h_tab = (flags & RESID_FLAG_IS_6581) ? h_t6581 : h_t8580;
        float cpu_ep = 0.0f;
        auto cpu_out = resid_cpu_ref::cpu_synthesize_note_ref(
            h_tab, ctrl.data(), freq.data(), pw.data(), ad.data(), sr.data(),
            cut.data(), res.data(), fmode.data(),
            max_frames, spf, n_out, tc.sr, rm_ratio,
            (flags & RESID_FLAG_VOICE_FILTERED) != 0,
            tc.aa != 0,
            (flags & RESID_FLAG_TRIM_TEST_F0) != 0,
            (flags & RESID_FLAG_PEAK_NORM) != 0,
            &cpu_ep
        );

        // GPU Fused
        uint8_t *d_ctrl, *d_ad, *d_sr, *d_cut, *d_res, *d_fmode, *d_flags;
        uint16_t *d_freq, *d_pw;
        float *d_rm, *d_out, *d_ep;
        CUDA_CHECK(cudaMalloc(&d_ctrl, max_frames));
        CUDA_CHECK(cudaMalloc(&d_freq, max_frames * sizeof(uint16_t)));
        CUDA_CHECK(cudaMalloc(&d_pw, max_frames * sizeof(uint16_t)));
        CUDA_CHECK(cudaMalloc(&d_ad, max_frames));
        CUDA_CHECK(cudaMalloc(&d_sr, max_frames));
        CUDA_CHECK(cudaMalloc(&d_cut, max_frames));
        CUDA_CHECK(cudaMalloc(&d_res, max_frames));
        CUDA_CHECK(cudaMalloc(&d_fmode, max_frames));
        CUDA_CHECK(cudaMalloc(&d_flags, 1));
        CUDA_CHECK(cudaMalloc(&d_rm, sizeof(float)));
        CUDA_CHECK(cudaMalloc(&d_out, n_out * sizeof(float)));
        CUDA_CHECK(cudaMalloc(&d_ep, sizeof(float)));

        CUDA_CHECK(cudaMemcpy(d_ctrl, ctrl.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_freq, freq.data(), max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_pw, pw.data(), max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_ad, ad.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_sr, sr.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_cut, cut.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_res, res.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_fmode, fmode.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_flags, &flags, 1, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_rm, &rm_ratio, sizeof(float), cudaMemcpyHostToDevice));

        if (tc.aa != 0 && (flags & RESID_FLAG_IS_6581) == 0u) {
            resid_fp_render_fused_8580_aa<<<1, 1>>>(
                d_t8580, d_t6581,
                d_ctrl, d_freq, d_pw, d_ad, d_sr, d_cut, d_res, d_fmode,
                d_flags, d_rm, nullptr, d_out, d_ep, nullptr,
                1, max_frames, spf, n_out, tc.sr, tc.aa, n_out, 1
            );
        } else if (tc.aa != 0 && (flags & RESID_FLAG_IS_6581) != 0u) {
            resid_fp_render_fused_6581_aa<<<1, 1>>>(
                d_t8580, d_t6581,
                d_ctrl, d_freq, d_pw, d_ad, d_sr, d_cut, d_res, d_fmode,
                d_flags, d_rm, nullptr, d_out, d_ep, nullptr,
                1, max_frames, spf, n_out, tc.sr, tc.aa, n_out, 1
            );
        } else {
            resid_fp_render_fused_batch<<<1, 1>>>(
                d_t8580, d_t6581,
                d_ctrl, d_freq, d_pw, d_ad, d_sr, d_cut, d_res, d_fmode,
                d_flags, d_rm, nullptr, d_out, d_ep, nullptr,
                1, max_frames, spf, n_out, tc.sr, tc.aa, n_out, 1
            );
        }
        CUDA_CHECK(cudaDeviceSynchronize());

        std::vector<float> gpu_out(n_out);
        float gpu_ep = 0.0f;
        CUDA_CHECK(cudaMemcpy(gpu_out.data(), d_out, n_out * sizeof(float), cudaMemcpyDeviceToHost));
        CUDA_CHECK(cudaMemcpy(&gpu_ep, d_ep, sizeof(float), cudaMemcpyDeviceToHost));

        ParityStats st = compare_buffers(gpu_out.data(), cpu_out.data(), n_out);
        bool ok = st.max_abs_err < 1e-4f && std::fabs(gpu_ep - cpu_ep) < 1e-6f;
        if (!ok) all_ok = false;

        printf("  %-52s | peak=%.4f | max_err=%.2e | rmse=%.2e | ep_err=%.2e | %s\n",
               tc.name, st.max_cpu_abs, st.max_abs_err, st.rmse, std::fabs(gpu_ep - cpu_ep),
               ok ? "PASS" : "FAIL");

        cudaFree(d_ctrl); cudaFree(d_freq); cudaFree(d_pw); cudaFree(d_ad); cudaFree(d_sr);
        cudaFree(d_cut); cudaFree(d_res); cudaFree(d_fmode); cudaFree(d_flags);
        cudaFree(d_rm); cudaFree(d_out); cudaFree(d_ep);
    }

    // Also test Dry + Filter-Grid Fan-Out (1 dry -> 64 filter specs, 8580)
    {
        const int sr_hz = 48000;
        const int spf = std::max(16, (int)std::llround((double)sr_hz / RESID_PAL_FPS));
        const int n_out = 69600;
        const int n_dry = n_out * 4;
        const int grid_n = 64;

        std::vector<uint8_t> ctrl(max_frames), ad(max_frames), sr(max_frames), cut_dummy(max_frames), res_dummy(max_frames), fmode_dummy(max_frames);
        std::vector<uint16_t> freq(max_frames), pw(max_frames);
        uint8_t base_flags = 0;
        float rm_ratio = 1.498f;
        fill_test_note(2, max_frames, ctrl.data(), freq.data(), pw.data(),
                       ad.data(), sr.data(), cut_dummy.data(), res_dummy.data(), fmode_dummy.data(), base_flags, rm_ratio);

        std::vector<uint8_t> grid_cut(grid_n * max_frames), grid_res(grid_n * max_frames), grid_fmode(grid_n * max_frames);
        std::vector<uint8_t> grid_flags(grid_n, RESID_FLAG_VOICE_FILTERED);
        for (int g = 0; g < grid_n; ++g) {
            uint8_t c_val = (uint8_t)(0x18 + (g / 8) * 0x1C);
            uint8_t r_val = (uint8_t)((g % 8) * 2);
            uint8_t m_val = (g & 1) ? 0x91u : 0xB1u;
            for (int f = 0; f < max_frames; ++f) {
                grid_cut[g * max_frames + f] = c_val;
                grid_res[g * max_frames + f] = r_val;
                grid_fmode[g * max_frames + f] = m_val;
            }
        }

        uint8_t *d_ctrl, *d_ad, *d_sr, *d_cut, *d_res, *d_fmode, *d_flags_dry, *d_flags_grid;
        uint16_t *d_freq, *d_pw;
        float *d_rm, *d_dry, *d_out;
        CUDA_CHECK(cudaMalloc(&d_ctrl, max_frames));
        CUDA_CHECK(cudaMalloc(&d_freq, max_frames * sizeof(uint16_t)));
        CUDA_CHECK(cudaMalloc(&d_pw, max_frames * sizeof(uint16_t)));
        CUDA_CHECK(cudaMalloc(&d_ad, max_frames));
        CUDA_CHECK(cudaMalloc(&d_sr, max_frames));
        CUDA_CHECK(cudaMalloc(&d_flags_dry, 1));
        CUDA_CHECK(cudaMalloc(&d_rm, sizeof(float)));
        CUDA_CHECK(cudaMalloc(&d_dry, n_dry * sizeof(float)));
        CUDA_CHECK(cudaMalloc(&d_cut, grid_n * max_frames));
        CUDA_CHECK(cudaMalloc(&d_res, grid_n * max_frames));
        CUDA_CHECK(cudaMalloc(&d_fmode, grid_n * max_frames));
        CUDA_CHECK(cudaMalloc(&d_flags_grid, grid_n));
        CUDA_CHECK(cudaMalloc(&d_out, (size_t)grid_n * n_out * sizeof(float)));

        uint8_t flag0 = 0;
        CUDA_CHECK(cudaMemcpy(d_ctrl, ctrl.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_freq, freq.data(), max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_pw, pw.data(), max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_ad, ad.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_sr, sr.data(), max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_flags_dry, &flag0, 1, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_rm, &rm_ratio, sizeof(float), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_cut, grid_cut.data(), grid_n * max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_res, grid_res.data(), grid_n * max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_fmode, grid_fmode.data(), grid_n * max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_flags_grid, grid_flags.data(), grid_n, cudaMemcpyHostToDevice));

        resid_fp_render_dry_batch<<<1, 1>>>(
            d_t8580, d_t6581, d_ctrl, d_freq, d_pw, d_ad, d_sr, d_flags_dry, d_rm, nullptr,
            d_dry, nullptr, 1, max_frames, spf * 4, n_dry, (uint32_t)(sr_hz * 4), n_dry, 1
        );
        resid_fp_apply_filter_batch<<<grid_n, 1>>>(
            d_t8580, d_t6581, d_dry, nullptr, d_cut, d_res, d_fmode, d_flags_grid, nullptr,
            d_out, nullptr, grid_n, max_frames, spf, n_out, sr_hz, 1, 0, 1, n_out, 1
        );
        CUDA_CHECK(cudaDeviceSynchronize());

        std::vector<float> gpu_grid(grid_n * n_out);
        CUDA_CHECK(cudaMemcpy(gpu_grid.data(), d_out, (size_t)grid_n * n_out * sizeof(float), cudaMemcpyDeviceToHost));

        float worst_err = 0.0f;
        for (int g = 0; g < grid_n; g += 9) {
            auto cpu_g = resid_cpu_ref::cpu_synthesize_note_ref(
                h_t8580, ctrl.data(), freq.data(), pw.data(), ad.data(), sr.data(),
                grid_cut.data() + g * max_frames, grid_res.data() + g * max_frames, grid_fmode.data() + g * max_frames,
                max_frames, spf, n_out, sr_hz, rm_ratio, true, true, false, false, nullptr
            );
            ParityStats st = compare_buffers(gpu_grid.data() + g * n_out, cpu_g.data(), n_out);
            if (st.max_abs_err > worst_err) worst_err = st.max_abs_err;
        }
        bool ok = worst_err < 1e-4f;
        if (!ok) all_ok = false;
        printf("  %-52s | worst_max_err=%.2e | %s\n",
               "Dry + 64-Filter-Grid Fan-Out (8580, 48kHz 4xAA)", worst_err, ok ? "PASS" : "FAIL");

        cudaFree(d_ctrl); cudaFree(d_freq); cudaFree(d_pw); cudaFree(d_ad); cudaFree(d_sr);
        cudaFree(d_flags_dry); cudaFree(d_rm); cudaFree(d_dry); cudaFree(d_cut); cudaFree(d_res);
        cudaFree(d_fmode); cudaFree(d_flags_grid); cudaFree(d_out);
    }
    printf("\n");
    return all_ok;
}

static double benchmark_cpu_baseline(const ChipTablesGpu& h_t8580, int n_notes, int max_frames, int spf, int n_out) {
    std::vector<uint8_t> ctrl(max_frames), ad(max_frames), sr(max_frames), cut(max_frames), res(max_frames), fmode(max_frames);
    std::vector<uint16_t> freq(max_frames), pw(max_frames);
    uint8_t flags = 0;
    float rm_ratio = 1.498f;
    fill_test_note(2, max_frames, ctrl.data(), freq.data(), pw.data(),
                   ad.data(), sr.data(), cut.data(), res.data(), fmode.data(), flags, rm_ratio);

    unsigned int n_threads = std::thread::hardware_concurrency();
    if (n_threads == 0) n_threads = 16;

    // Warmup 1 note
    auto w = resid_cpu_ref::cpu_synthesize_note_ref(
        h_t8580, ctrl.data(), freq.data(), pw.data(), ad.data(), sr.data(),
        cut.data(), res.data(), fmode.data(), max_frames, spf, n_out, 48000, rm_ratio,
        true, true, false, false, nullptr
    );
    volatile float sink = w[n_out / 2];
    (void)sink;

    auto t0 = std::chrono::high_resolution_clock::now();
    std::vector<std::thread> workers;
    workers.reserve(n_threads);
    for (unsigned int tid = 0; tid < n_threads; ++tid) {
        int start = (n_notes * (int)tid) / (int)n_threads;
        int end = (n_notes * (int)(tid + 1)) / (int)n_threads;
        workers.emplace_back([&, start, end]() {
            for (int i = start; i < end; ++i) {
                auto out = resid_cpu_ref::cpu_synthesize_note_ref(
                    h_t8580, ctrl.data(), freq.data(), pw.data(), ad.data(), sr.data(),
                    cut.data(), res.data(), fmode.data(), max_frames, spf, n_out, 48000, rm_ratio,
                    true, true, false, false, nullptr
                );
                if (out[0] > 1e9f) printf("unreachable\n");
            }
        });
    }
    for (auto& th : workers) th.join();
    auto t1 = std::chrono::high_resolution_clock::now();
    double ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
    double notes_per_sec = (double)n_notes / (ms * 1e-3);
    printf("CPU Baseline (%u HW threads, %d notes @ 48kHz 4xAA): %.2f ms -> %.1f notes/sec\n\n",
           n_threads, n_notes, ms, notes_per_sec);
    return notes_per_sec;
}

static void run_gpu_benchmarks(const ChipTablesGpu* d_t8580, const ChipTablesGpu* d_t6581, double cpu_notes_per_sec) {
    const int batch_sizes[] = { 64, 256, 512, 1024, 2048 };
    const int max_n = 2048;
    const int max_frames = 73;
    const uint32_t sr_hz = 48000;
    const int spf = std::max(16, (int)std::llround((double)sr_hz / RESID_PAL_FPS)); // 958
    const int n_out = 69600; // 1.45 s @ 48 kHz (278,400 internal 192 kHz ticks)

    // Pinned host buffers for realistic fast H2D + D2H measurement
    uint8_t *h_ctrl, *h_ad, *h_sr, *h_cut, *h_res, *h_fmode, *h_flags;
    uint16_t *h_freq, *h_pw;
    float *h_rm, *h_out, *h_ep;

    CUDA_CHECK(cudaHostAlloc(&h_ctrl,  (size_t)max_n * max_frames, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_freq,  (size_t)max_n * max_frames * sizeof(uint16_t), cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_pw,    (size_t)max_n * max_frames * sizeof(uint16_t), cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_ad,    (size_t)max_n * max_frames, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_sr,    (size_t)max_n * max_frames, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_cut,   (size_t)max_n * max_frames, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_res,   (size_t)max_n * max_frames, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_fmode, (size_t)max_n * max_frames, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_flags, (size_t)max_n, cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_rm,    (size_t)max_n * sizeof(float), cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_out,   (size_t)max_n * n_out * sizeof(float), cudaHostAllocDefault));
    CUDA_CHECK(cudaHostAlloc(&h_ep,    (size_t)max_n * sizeof(float), cudaHostAllocDefault));

    uint8_t *d_ctrl, *d_ad, *d_sr, *d_cut, *d_res, *d_fmode, *d_flags;
    uint16_t *d_freq, *d_pw;
    float *d_rm, *d_out, *d_tmp, *d_ep;

    CUDA_CHECK(cudaMalloc(&d_ctrl,  (size_t)max_n * max_frames));
    CUDA_CHECK(cudaMalloc(&d_freq,  (size_t)max_n * max_frames * sizeof(uint16_t)));
    CUDA_CHECK(cudaMalloc(&d_pw,    (size_t)max_n * max_frames * sizeof(uint16_t)));
    CUDA_CHECK(cudaMalloc(&d_ad,    (size_t)max_n * max_frames));
    CUDA_CHECK(cudaMalloc(&d_sr,    (size_t)max_n * max_frames));
    CUDA_CHECK(cudaMalloc(&d_cut,   (size_t)max_n * max_frames));
    CUDA_CHECK(cudaMalloc(&d_res,   (size_t)max_n * max_frames));
    CUDA_CHECK(cudaMalloc(&d_fmode, (size_t)max_n * max_frames));
    CUDA_CHECK(cudaMalloc(&d_flags, (size_t)max_n));
    CUDA_CHECK(cudaMalloc(&d_rm,    (size_t)max_n * sizeof(float)));
    CUDA_CHECK(cudaMalloc(&d_out,   (size_t)max_n * n_out * sizeof(float)));
    CUDA_CHECK(cudaMalloc(&d_tmp,   (size_t)max_n * n_out * sizeof(float)));
    CUDA_CHECK(cudaMalloc(&d_ep,    (size_t)max_n * sizeof(float)));

    auto populate_workload = [&](bool use_6581) {
        for (int n = 0; n < max_n; ++n) {
            int kind = use_6581 ? (4 + (n & 1)) : (n % 4);
            uint8_t fl = 0;
            float rm = 1.498f;
            fill_test_note(kind, max_frames,
                h_ctrl + (size_t)n * max_frames,
                h_freq + (size_t)n * max_frames,
                h_pw   + (size_t)n * max_frames,
                h_ad   + (size_t)n * max_frames,
                h_sr   + (size_t)n * max_frames,
                h_cut  + (size_t)n * max_frames,
                h_res  + (size_t)n * max_frames,
                h_fmode+ (size_t)n * max_frames,
                fl, rm);
            // Force all filtered for realistic full-pipeline load, clear trim_f0/peak_norm overhead variance
            fl = RESID_FLAG_VOICE_FILTERED | (use_6581 ? RESID_FLAG_IS_6581 : 0u);
            h_flags[n] = fl;
            h_rm[n] = rm;
        }
    };

    cudaEvent_t ev_start, ev_stop;
    CUDA_CHECK(cudaEventCreate(&ev_start));
    CUDA_CHECK(cudaEventCreate(&ev_stop));

    auto run_suite = [&](const char* label, bool use_6581, int block_dim_mode, bool coalesced_transpose) {
        populate_workload(use_6581);
        printf("=== RTX 4090 Benchmark: %s (48kHz 4xAA, 192kHz internal, 69600 out / 278400 ticks) ===\n", label);
        printf("  %6s | %10s | %12s | %12s | %12s | %10s\n",
               "N", "BlockDim", "Kernel (ms)", "Total (ms)", "Notes/sec", "vs CPU");
        printf("  -------+------------+--------------+--------------+--------------+-----------\n");

        for (int N : batch_sizes) {
            int bdim = (block_dim_mode > 0) ? block_dim_mode : std::max(1, std::min(32, (N + 127) / 128));
            // Wait: if block_dim_mode == -1, pick power of 2 or exact small bdim to fill 128 SMs!
            if (block_dim_mode == -1) {
                bdim = 1; // 1 thread/warp per block -> max SM spread + zero cross-note warp divergence!
            } else if (block_dim_mode == -2) {
                if (N <= 256) bdim = 1;
                else if (N <= 512) bdim = 4;
                else if (N <= 1024) bdim = 8;
                else bdim = 16;
            }
            int gdim = (N + bdim - 1) / bdim;

            auto upload = [&]() {
                CUDA_CHECK(cudaMemcpyAsync(d_ctrl,  h_ctrl,  (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_freq,  h_freq,  (size_t)N * max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_pw,    h_pw,    (size_t)N * max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_ad,    h_ad,    (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_sr,    h_sr,    (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_cut,   h_cut,   (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_res,   h_res,   (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_fmode, h_fmode, (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_flags, h_flags, (size_t)N, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_rm,    h_rm,    (size_t)N * sizeof(float), cudaMemcpyHostToDevice));
            };

            auto launch_kernel = [&]() {
                if (!coalesced_transpose) {
                    if (!use_6581) {
                        resid_fp_render_fused_8580_aa<<<gdim, bdim>>>(
                            d_t8580, d_t6581,
                            d_ctrl, d_freq, d_pw, d_ad, d_sr, d_cut, d_res, d_fmode,
                            d_flags, d_rm, nullptr, d_out, d_ep, nullptr,
                            N, max_frames, spf, n_out, sr_hz, 1, n_out, 1
                        );
                    } else {
                        resid_fp_render_fused_6581_aa<<<gdim, bdim>>>(
                            d_t8580, d_t6581,
                            d_ctrl, d_freq, d_pw, d_ad, d_sr, d_cut, d_res, d_fmode,
                            d_flags, d_rm, nullptr, d_out, d_ep, nullptr,
                            N, max_frames, spf, n_out, sr_hz, 1, n_out, 1
                        );
                    }
                } else {
                    resid_fp_render_fused_8580_aa<<<gdim, bdim>>>(
                        d_t8580, d_t6581,
                        d_ctrl, d_freq, d_pw, d_ad, d_sr, d_cut, d_res, d_fmode,
                        d_flags, d_rm, nullptr, d_tmp, d_ep, nullptr,
                        N, max_frames, spf, n_out, sr_hz, 1, 1, N
                    );
                    dim3 tb(32, 32);
                    dim3 tg((N + 31) / 32, (n_out + 31) / 32);
                    resid_fp_transpose_f32<<<tg, tb>>>(d_tmp, d_out, n_out, N);
                }
            };

            // Warmup
            upload();
            launch_kernel();
            CUDA_CHECK(cudaDeviceSynchronize());

            const int iters = (N <= 256) ? 5 : 3;

            // 1. Kernel-only timing
            float kern_ms_sum = 0.0f;
            for (int it = 0; it < iters; ++it) {
                CUDA_CHECK(cudaEventRecord(ev_start));
                launch_kernel();
                CUDA_CHECK(cudaEventRecord(ev_stop));
                CUDA_CHECK(cudaEventSynchronize(ev_stop));
                float ms = 0.0f;
                CUDA_CHECK(cudaEventElapsedTime(&ms, ev_start, ev_stop));
                kern_ms_sum += ms;
            }
            double kern_ms = (double)kern_ms_sum / iters;

            // 2. End-to-end (H2D + Kernel + D2H) wall-clock timing
            double total_ms_sum = 0.0;
            for (int it = 0; it < iters; ++it) {
                auto t0 = std::chrono::high_resolution_clock::now();
                upload();
                launch_kernel();
                CUDA_CHECK(cudaMemcpyAsync(h_out, d_out, (size_t)N * n_out * sizeof(float), cudaMemcpyDeviceToHost));
                CUDA_CHECK(cudaMemcpyAsync(h_ep, d_ep, (size_t)N * sizeof(float), cudaMemcpyDeviceToHost));
                CUDA_CHECK(cudaDeviceSynchronize());
                auto t1 = std::chrono::high_resolution_clock::now();
                total_ms_sum += std::chrono::duration<double, std::milli>(t1 - t0).count();
            }
            double total_ms = total_ms_sum / iters;
            double nps_kern = (double)N / (kern_ms * 1e-3);
            double nps_tot = (double)N / (total_ms * 1e-3);
            double speedup = nps_tot / cpu_notes_per_sec;

            printf("  %6d | %10d | %12.2f | %12.2f | %10.0f (k:%6.0f) | %8.2fx\n",
                   N, bdim, kern_ms, total_ms, nps_tot, nps_kern, speedup);
        }
        printf("\n");
    };

    // Compare blockDim=32 vs blockDim=1 (zero divergence, max SM spread) vs coalesced+transpose
    run_suite("8580 Fused (blockDim=32, note-major)", false, 32, false);
    run_suite("8580 Fused (blockDim=1, zero-div SM-spread, note-major)", false, -1, false);
    run_suite("8580 Fused (blockDim=1, coalesced+transpose)", false, -1, true);
    run_suite("6581 Fused (blockDim=1, zero-div SM-spread, note-major)", true, -1, false);

    // Saturation scaling check at N = 4096 & 8192 (8580 Fused, 48kHz 4xAA)
    {
        printf("=== RTX 4090 Saturation Scaling (8580 Fused, 48kHz 4xAA, N = 4096 & 8192) ===\n");
        const int sat_sizes[] = { 4096, 8192 };
        const int sat_max_n = 8192;
        uint8_t *s_ctrl, *s_ad, *s_sr, *s_cut, *s_res, *s_fmode, *s_flags;
        uint16_t *s_freq, *s_pw;
        float *s_rm, *s_out, *s_ep;
        CUDA_CHECK(cudaMalloc(&s_ctrl,  (size_t)sat_max_n * max_frames));
        CUDA_CHECK(cudaMalloc(&s_freq,  (size_t)sat_max_n * max_frames * sizeof(uint16_t)));
        CUDA_CHECK(cudaMalloc(&s_pw,    (size_t)sat_max_n * max_frames * sizeof(uint16_t)));
        CUDA_CHECK(cudaMalloc(&s_ad,    (size_t)sat_max_n * max_frames));
        CUDA_CHECK(cudaMalloc(&s_sr,    (size_t)sat_max_n * max_frames));
        CUDA_CHECK(cudaMalloc(&s_cut,   (size_t)sat_max_n * max_frames));
        CUDA_CHECK(cudaMalloc(&s_res,   (size_t)sat_max_n * max_frames));
        CUDA_CHECK(cudaMalloc(&s_fmode, (size_t)sat_max_n * max_frames));
        CUDA_CHECK(cudaMalloc(&s_flags, (size_t)sat_max_n));
        CUDA_CHECK(cudaMalloc(&s_rm,    (size_t)sat_max_n * sizeof(float)));
        CUDA_CHECK(cudaMalloc(&s_out,   (size_t)sat_max_n * n_out * sizeof(float)));
        CUDA_CHECK(cudaMalloc(&s_ep,    (size_t)sat_max_n * sizeof(float)));
        populate_workload(false);
        for (int off = 0; off < sat_max_n; off += max_n) {
            CUDA_CHECK(cudaMemcpy(s_ctrl  + (size_t)off * max_frames, h_ctrl,  (size_t)max_n * max_frames, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_freq  + (size_t)off * max_frames, h_freq,  (size_t)max_n * max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_pw    + (size_t)off * max_frames, h_pw,    (size_t)max_n * max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_ad    + (size_t)off * max_frames, h_ad,    (size_t)max_n * max_frames, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_sr    + (size_t)off * max_frames, h_sr,    (size_t)max_n * max_frames, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_cut   + (size_t)off * max_frames, h_cut,   (size_t)max_n * max_frames, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_res   + (size_t)off * max_frames, h_res,   (size_t)max_n * max_frames, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_fmode + (size_t)off * max_frames, h_fmode, (size_t)max_n * max_frames, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_flags + off, h_flags, (size_t)max_n, cudaMemcpyHostToDevice));
            CUDA_CHECK(cudaMemcpy(s_rm    + off, h_rm,    (size_t)max_n * sizeof(float), cudaMemcpyHostToDevice));
        }
        for (int N : sat_sizes) {
            int bdim = 32;
            int gdim = (N + bdim - 1) / bdim;
            resid_fp_render_fused_8580_aa<<<gdim, bdim>>>(
                d_t8580, d_t6581, s_ctrl, s_freq, s_pw, s_ad, s_sr, s_cut, s_res, s_fmode,
                s_flags, s_rm, nullptr, s_out, s_ep, nullptr, N, max_frames, spf, n_out, sr_hz, 1, n_out, 1
            );
            CUDA_CHECK(cudaDeviceSynchronize());
            CUDA_CHECK(cudaEventRecord(ev_start));
            resid_fp_render_fused_8580_aa<<<gdim, bdim>>>(
                d_t8580, d_t6581, s_ctrl, s_freq, s_pw, s_ad, s_sr, s_cut, s_res, s_fmode,
                s_flags, s_rm, nullptr, s_out, s_ep, nullptr, N, max_frames, spf, n_out, sr_hz, 1, n_out, 1
            );
            CUDA_CHECK(cudaEventRecord(ev_stop));
            CUDA_CHECK(cudaEventSynchronize(ev_stop));
            float ms = 0.0f;
            CUDA_CHECK(cudaEventElapsedTime(&ms, ev_start, ev_stop));
            printf("  N=%5d (blockDim=%d) | Kernel: %7.2f ms | %8.0f notes/sec | %.2fx vs CPU\n",
                   N, bdim, ms, (double)N / ((double)ms * 1e-3), ((double)N / ((double)ms * 1e-3)) / cpu_notes_per_sec);
        }
        printf("\n");
        cudaFree(s_ctrl); cudaFree(s_freq); cudaFree(s_pw); cudaFree(s_ad); cudaFree(s_sr);
        cudaFree(s_cut); cudaFree(s_res); cudaFree(s_fmode); cudaFree(s_flags);
        cudaFree(s_rm); cudaFree(s_out); cudaFree(s_ep);
    }

    // Filter-Grid Fan-Out benchmark (1 dry -> N filter specs, 8580, 48kHz 4xAA)
    {
        printf("=== RTX 4090 Benchmark: Filter-Grid Fan-Out (1 Dry -> N Filter Specs, 8580, 48kHz 4xAA) ===\n");
        printf("  %6s | %10s | %12s | %12s | %12s\n",
               "N", "BlockDim", "Kernel (ms)", "Total (ms)", "Evals/sec");
        printf("  -------+------------+--------------+--------------+-------------\n");
        populate_workload(false);
        const int n_dry = n_out * 4;
        float* d_dry;
        CUDA_CHECK(cudaMalloc(&d_dry, (size_t)n_dry * sizeof(float)));
        CUDA_CHECK(cudaMemcpy(d_ctrl,  h_ctrl,  max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_freq,  h_freq,  max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_pw,    h_pw,    max_frames * sizeof(uint16_t), cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_ad,    h_ad,    max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_sr,    h_sr,    max_frames, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_flags, h_flags, 1, cudaMemcpyHostToDevice));
        CUDA_CHECK(cudaMemcpy(d_rm,    h_rm,    sizeof(float), cudaMemcpyHostToDevice));
        resid_fp_render_dry_batch<<<1, 1>>>(
            d_t8580, d_t6581, d_ctrl, d_freq, d_pw, d_ad, d_sr, d_flags, d_rm, nullptr,
            d_dry, nullptr, 1, max_frames, spf * 4, n_dry, sr_hz * 4, n_dry, 1
        );
        CUDA_CHECK(cudaDeviceSynchronize());

        for (int N : batch_sizes) {
            int bdim = (N <= 256) ? 1 : (N <= 512 ? 4 : (N <= 1024 ? 8 : 16));
            int gdim = (N + bdim - 1) / bdim;

            auto upload_f = [&]() {
                CUDA_CHECK(cudaMemcpyAsync(d_cut,   h_cut,   (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_res,   h_res,   (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_fmode, h_fmode, (size_t)N * max_frames, cudaMemcpyHostToDevice));
                CUDA_CHECK(cudaMemcpyAsync(d_flags, h_flags, (size_t)N, cudaMemcpyHostToDevice));
            };
            auto launch_f = [&]() {
                resid_fp_apply_filter_8580<<<gdim, bdim>>>(
                    d_t8580, d_t6581, d_dry, nullptr, d_cut, d_res, d_fmode, d_flags, nullptr,
                    d_out, nullptr, N, max_frames, spf, n_out, sr_hz, 1, 0, 1, n_out, 1
                );
            };
            upload_f();
            launch_f();
            CUDA_CHECK(cudaDeviceSynchronize());

            const int iters = 3;
            float kern_ms_sum = 0.0f;
            for (int it = 0; it < iters; ++it) {
                CUDA_CHECK(cudaEventRecord(ev_start));
                launch_f();
                CUDA_CHECK(cudaEventRecord(ev_stop));
                CUDA_CHECK(cudaEventSynchronize(ev_stop));
                float ms = 0.0f;
                CUDA_CHECK(cudaEventElapsedTime(&ms, ev_start, ev_stop));
                kern_ms_sum += ms;
            }
            double kern_ms = (double)kern_ms_sum / iters;

            double total_ms_sum = 0.0;
            for (int it = 0; it < iters; ++it) {
                auto t0 = std::chrono::high_resolution_clock::now();
                upload_f();
                launch_f();
                CUDA_CHECK(cudaMemcpyAsync(h_out, d_out, (size_t)N * n_out * sizeof(float), cudaMemcpyDeviceToHost));
                CUDA_CHECK(cudaDeviceSynchronize());
                auto t1 = std::chrono::high_resolution_clock::now();
                total_ms_sum += std::chrono::duration<double, std::milli>(t1 - t0).count();
            }
            double total_ms = total_ms_sum / iters;
            printf("  %6d | %10d | %12.2f | %12.2f | %10.0f (k:%6.0f)\n",
                   N, bdim, kern_ms, total_ms, (double)N / (total_ms * 1e-3), (double)N / (kern_ms * 1e-3));
        }
        cudaFree(d_dry);
        printf("\n");
    }

    cudaEventDestroy(ev_start);
    cudaEventDestroy(ev_stop);

    cudaFree(d_ctrl); cudaFree(d_freq); cudaFree(d_pw); cudaFree(d_ad); cudaFree(d_sr);
    cudaFree(d_cut); cudaFree(d_res); cudaFree(d_fmode); cudaFree(d_flags);
    cudaFree(d_rm); cudaFree(d_out); cudaFree(d_tmp); cudaFree(d_ep);

    cudaFreeHost(h_ctrl); cudaFreeHost(h_freq); cudaFreeHost(h_pw); cudaFreeHost(h_ad); cudaFreeHost(h_sr);
    cudaFreeHost(h_cut); cudaFreeHost(h_res); cudaFreeHost(h_fmode); cudaFreeHost(h_flags);
    cudaFreeHost(h_rm); cudaFreeHost(h_out); cudaFreeHost(h_ep);
}

int main(int argc, char** argv) {
    (void)argc; (void)argv;
    cudaDeviceProp prop{};
    CUDA_CHECK(cudaGetDeviceProperties(&prop, 0));
    printf("Device: %s (SM %d.%d, %d SMs, %.1f GB VRAM, L2 %.1f MB)\n\n",
           prop.name, prop.major, prop.minor, prop.multiProcessorCount,
           (double)prop.totalGlobalMem / (1024.0 * 1024.0 * 1024.0),
           (double)prop.l2CacheSize / (1024.0 * 1024.0));

    auto raw_wt = resid_cpu_ref::load_wavetables_bin();
    ChipTablesGpu h_t8580{}, h_t6581{};
    resid_cpu_ref::build_chip_tables(false, raw_wt, h_t8580);
    resid_cpu_ref::build_chip_tables(true,  raw_wt, h_t6581);

    ChipTablesGpu *d_t8580 = nullptr, *d_t6581 = nullptr;
    CUDA_CHECK(cudaMalloc(&d_t8580, sizeof(ChipTablesGpu)));
    CUDA_CHECK(cudaMalloc(&d_t6581, sizeof(ChipTablesGpu)));
    CUDA_CHECK(cudaMemcpy(d_t8580, &h_t8580, sizeof(ChipTablesGpu), cudaMemcpyHostToDevice));
    CUDA_CHECK(cudaMemcpy(d_t6581, &h_t6581, sizeof(ChipTablesGpu), cudaMemcpyHostToDevice));

    bool ok = run_parity_suite(d_t8580, d_t6581, h_t8580, h_t6581);
    if (!ok) {
        fprintf(stderr, "PARITY CHECK FAILED!\n");
        return 1;
    }

    const int spf = std::max(16, (int)std::llround(48000.0 / RESID_PAL_FPS));
    double cpu_nps = benchmark_cpu_baseline(h_t8580, 128, 73, spf, 69600);
    run_gpu_benchmarks(d_t8580, d_t6581, cpu_nps);

    cudaFree(d_t8580);
    cudaFree(d_t6581);
    return 0;
}
