#[cfg(test)]
mod tests {
    use crate::audio_player::{
        self, render_midi_preview_pcm, MidiPreviewCtrl, MidiPreviewNote,
    };
    use crate::autotune::{
        eval_filter_grid_parallel, optimize_instrument_sa, optimize_instrument_sa_ex,
        refine_instrument_variants_ex, render_cross_sid_mix, trim_preroll_silence,
        CrossSidVariantsResult, InstrumentVariantsResult, NoteSample, SearchOptions,
    };
    use crate::drums::Drum2SidResult;
    use crate::loss::{compute_audio_features, compute_patch_loss, compute_patch_loss_ms, AudioFeatures};
    use crate::sf2_synth::render_fallback_probe;
    use crate::sid_model::RESID_WAVETABLES;
    use crate::*;

    #[test]
    fn test_version_and_wavetables() {
        assert_eq!(chipforge_dsp_version(), 1);
        assert_eq!(RESID_WAVETABLES.len(), 32768);
    }

    #[test]
    fn test_adsr_envelope_and_silence() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g = SidGenome {
            ad: 0x05, // A=0 (2ms), D=5 (168ms)
            sr: 0x05, // S=0 (decays to 0!), R=5
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x21; // Sawtooth
        let (wav, env_peak) = renderer.synthesize_genome(&g, crate::sid_model::SynthNoteParams::new(60, 0.8, 1.0, 1), None, true);
        assert!(env_peak > 0.90, "expected full attack peak, got {env_peak}");
        let n = wav.len();
        let early_rms = (wav[..500].iter().map(|v| v * v).sum::<f32>() / 500.0).sqrt();
        let tail_rms = (wav[n - 1000..].iter().map(|v| v * v).sum::<f32>() / 1000.0).sqrt();
        assert!(early_rms > 0.05, "expected strong onset, got {early_rms}");
        assert!(tail_rms < 0.02, "expected S=0 decay to near silence, got {tail_rms}");
    }

    #[test]
    fn test_polyblep_and_combined_wavetables() {
        for &is_6581 in &[false, true] {
            let renderer = FastGt2SidRenderer::new(22050, is_6581, 1);
            for &wave in &[0x11u8, 0x21, 0x41, 0x31, 0x51, 0x61, 0x71, 0x81] {
                let mut g = SidGenome {
                    ad: 0x08,
                    sr: 0xA8,
                    ..SidGenome::default()
                };
                g.wt_wave[0] = wave;
                let (wav, peak) = renderer.synthesize_genome(&g, crate::sid_model::SynthNoteParams::new(64, 0.35, 1.0, 1), None, true);
                assert!(peak > 0.5);
                assert!(!wav.is_empty());
                assert!(wav.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
                let rms = (wav.iter().map(|v| v * v).sum::<f32>() / wav.len() as f32).sqrt();
                // Real MOS 6581 PST (0x71) is physically very quiet (~0.01-0.02 RMS in reSID-fp)
                let min_rms = if is_6581 && wave == 0x71 { 0.004 } else { 0.02 };
                assert!(rms > min_rms, "wave 0x{wave:02X} (6581={is_6581}) produced near-silent RMS {rms}");
            }
        }
    }

    #[test]
    fn test_svf_filter_lp_hp_bp() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g = SidGenome {
            ad: 0x08,
            sr: 0xF8,
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x21; // Bright sawtooth at C5 (523 Hz)
        let (dry, n_frames, has_t0, _) = renderer.synthesize_prefilter_dry(&g, 72, 0.4, 1.0, 1, true);
        let unfilt = renderer.apply_filter_to_dry_ex(&dry, n_frames, has_t0, None, 0, true, false, 72);
        let lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x10, // ~330 Hz LP (below 523 Hz fundamental)
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let lp_out = renderer.apply_filter_to_dry_ex(&dry, n_frames, has_t0, Some(&lp), 0, true, false, 72);
        let feat_unfilt = compute_audio_features(&unfilt, 22050, 72, Some(0.4), 1.0);
        let feat_lp = compute_audio_features(&lp_out, 22050, 72, Some(0.4), 1.0);
        assert!(
            feat_lp.sust_centroid < feat_unfilt.sust_centroid,
            "LP filter should lower centroid ({} vs {})",
            feat_lp.sust_centroid,
            feat_unfilt.sust_centroid
        );

        let hp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x60, // ~6261 Hz HP
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let hp_out = renderer.apply_filter_to_dry_ex(&dry, n_frames, has_t0, Some(&hp), 0, true, false, 72);
        let feat_hp = compute_audio_features(&hp_out, 22050, 72, Some(0.4), 1.0);
        assert!(
            feat_hp.sust_centroid > feat_unfilt.sust_centroid,
            "HP filter should raise centroid ({} vs {})",
            feat_hp.sust_centroid,
            feat_unfilt.sust_centroid
        );
    }

    #[test]
    fn test_fft_erb_features_and_loss() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g_saw = SidGenome::default();
        g_saw.wt_wave[0] = 0x21;
        g_saw.ad = 0x08;
        g_saw.sr = 0xC8;

        let mut g_tri = g_saw;
        g_tri.wt_wave[0] = 0x11;

        let (w_saw, p_saw) = renderer.synthesize_genome(&g_saw, crate::sid_model::SynthNoteParams::new(60, 0.5, 1.0, 1), None, true);
        let (w_tri, p_tri) = renderer.synthesize_genome(&g_tri, crate::sid_model::SynthNoteParams::new(60, 0.5, 1.0, 1), None, true);
        let f_saw = compute_audio_features(&w_saw, 22050, 60, Some(0.5), p_saw);
        let f_tri = compute_audio_features(&w_tri, 22050, 60, Some(0.5), p_tri);

        let self_loss = compute_patch_loss(std::slice::from_ref(&f_saw), std::slice::from_ref(&f_saw), &g_saw, &[1.0], 0.0);
        let cross_loss = compute_patch_loss(&[f_saw], &[f_tri], &g_tri, &[1.0], 0.0);
        assert!(self_loss < 1e-6, "self loss should be ~0, got {self_loss}");
        assert!(cross_loss > 0.1, "saw vs tri loss should be > 0.1, got {cross_loss}");
    }

    #[test]
    fn test_sa_optimization_and_filter_grid() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut target_g = SidGenome::default();
        target_g.wt_wave[0] = 0x21; // Sawtooth
        target_g.ad = 0x06;
        target_g.sr = 0xC6;

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.40,
            velocity_dyn: 1.0,
        };
        let (ref_wav, ref_peak) = renderer.synthesize_genome(&target_g, crate::sid_model::SynthNoteParams::new(sample.midi_pitch, sample.gate_sec as f64, 1.0, 1), None, true);
        let ref_feat = compute_audio_features(&ref_wav, 22050, sample.midi_pitch, Some(sample.gate_sec as f64), ref_peak);

        let mut bad_seed = SidGenome::default();
        bad_seed.wt_wave[0] = 0x11; // Triangle
        bad_seed.ad = 0x64; // Slow attack
        bad_seed.sr = 0x34;

        let (init_loss, best_loss, best_g) = optimize_instrument_sa(
            &[sample],
            std::slice::from_ref(&ref_feat),
            &bad_seed,
            None,
            crate::autotune::InstrumentSaConfig {
                iterations: 220,
                task_seed: 42,
                voices_mode: 1,
                multispeed: 1,
                brightness: 0.0,
            },
            &renderer,
        );
        assert!(
            best_loss < init_loss * 0.5,
            "SA should strongly reduce loss (init={init_loss}, best={best_loss})"
        );
        assert_eq!(best_g.wt_wave[0] & 0xF0, 0x20, "expected SA to discover sawtooth 0x21, got 0x{:02X}", best_g.wt_wave[0]);

        let filters = vec![
            FilterSpec { filt_enabled: 0, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0x10, filt_res: 2, filt_voice_mask: 0x07, ..Default::default() },
            FilterSpec { filt_enabled: 1, filt_mode: 0x90, filt_cutoff: 0xF0, filt_res: 0, filt_voice_mask: 0x07, ..Default::default() },
        ];
        let losses = eval_filter_grid_parallel(&[sample], &[ref_feat], &[target_g], &filters, 1, 0.0, &renderer);
        assert_eq!(losses.len(), 3);
        assert!(losses[0] < losses[1], "unfiltered should match unfiltered target better than heavy LP ({} vs {})", losses[0], losses[1]);
    }

    #[test]
    fn test_chipforge_optimize_drum() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome {
            role_ch: 2,
            ad: 0x07,
            sr: 0x06,
            gatetimer: 0x02,
            firstwave: 0x09,
            wt_len: 2,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x81;
        target_g.wt_note[0] = 0xDC;
        target_g.wt_wave[1] = 0x81;
        target_g.wt_note[1] = 0xD6;

        let sample = NoteSample {
            midi_pitch: 42,
            gate_sec: 0.16,
            velocity_dyn: 1.0,
        };
        let (ref_wav, _) = renderer.synthesize_genome(&target_g, crate::sid_model::SynthNoteParams::new(sample.midi_pitch, 0.35, 1.0, 1), None, true);

        let mut bad_seed = SidGenome {
            ad: 0x02,
            sr: 0x02,
            wt_len: 1,
            ..SidGenome::default()
        };
        bad_seed.wt_wave[0] = 0x11;
        bad_seed.wt_note[0] = 0x8C;

        let mut out_best = SidGenome::default();
        let mut out_filter = FilterSpec::default();
        let mut init_loss = 0.0f32;
        let mut best_loss = 0.0f32;
        let rc = unsafe {
            chipforge_optimize_drum_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &bad_seed,
                40,
                12345,
                sr,
                0,
                1,
                0,
                &mut out_best,
                &mut out_filter,
                &mut init_loss,
                &mut best_loss,
            )
        };
        assert_eq!(rc, 0);
        assert_eq!(out_filter.filt_enabled, 0, "dry drum optimization must leave filter disabled");
        assert!(
            best_loss < init_loss,
            "drum optimizer should improve over bad seed (init={init_loss}, best={best_loss})"
        );
        assert_eq!(out_best.ad & 0xF0, 0x00, "drum attack nibble must be 0");
        assert!(out_best.wt_len >= 1 && out_best.wt_len <= 8);
    }

    #[test]
    fn test_chipforge_refine_legato_retrigger() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut sust_g = SidGenome {
            ad: 0x45, // A=4, D=5
            sr: 0xC5, // S=12, R=5 (D <= R -> No-HR LFSR safe when R <= A, or let refiner pick safe)
            gatetimer: 0x81,
            firstwave: 0xFF,
            wt_len: 1,
            ..SidGenome::default()
        };
        sust_g.wt_wave[0] = 0x21;
        sust_g.wt_note[0] = 0x00;

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.35,
            velocity_dyn: 1.0,
        };
        let (ref_wav, _) = renderer.synthesize_genome(&sust_g, crate::sid_model::SynthNoteParams::new(sample.midi_pitch, sample.gate_sec as f64, 1.0, 1), None, true);

        // Start from a genome with HR and a leading 0x81 noise crack
        let mut seed_g = sust_g;
        seed_g.gatetimer = 0x02;
        seed_g.firstwave = 0x09;
        seed_g.wt_len = 2;
        seed_g.wt_wave[0] = 0x81;
        seed_g.wt_note[0] = 0xD6;
        seed_g.wt_wave[1] = 0x21;
        seed_g.wt_note[1] = 0x00;

        let mut out_g = SidGenome::default();
        let rc = unsafe {
            chipforge_refine_legato_retrigger(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed_g,
                std::ptr::null(),
                sr,
                0,
                1,
                0.0,
                &mut out_g,
            )
        };
        assert_eq!(rc, 0);
        // Either HR >= 2 ticks or No-HR (0x81 LFSR-safe or >= 0x82)
        if (out_g.gatetimer & 0x80) != 0 {
            if out_g.gatetimer == 0x81 {
                assert!(
                    crate::sid_model::is_nohr_lfsr_safe(out_g.ad, out_g.sr),
                    "0x81 No-HR must satisfy D <= R <= A (ad=0x{:02X}, sr=0x{:02X})",
                    out_g.ad,
                    out_g.sr
                );
            }
        } else {
            assert!(out_g.gatetimer >= 0x02);
        }

        // Null pointer safety check
        let rc_err = unsafe {
            chipforge_refine_legato_retrigger(
                std::ptr::null(),
                0,
                &sample,
                &seed_g,
                std::ptr::null(),
                sr,
                0,
                1,
                0.0,
                &mut out_g,
            )
        };
        assert_eq!(rc_err, -1);
    }

    #[test]
    fn preview_renderers_produce_non_empty_stereo_pcm() {
        let midi_notes = [MidiPreviewNote {
            start_sec: 0.0,
            dur_sec: 0.25,
            channel: 0,
            pitch: 60,
            vel: 100,
            prog: 0,
        }];
        let midi_pcm = render_midi_preview_pcm(None, &midi_notes, &[], 44100);
        assert!(midi_pcm.len() > 20000);
        assert!(midi_pcm.iter().any(|&v| v.abs() > 0.01));

        let tier = SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            target_chip: 0,
            is_same_chip: 0,
            _pad: 0,
        };
        let layer = SequenceLayerSpec {
            genome: SidGenome {
                ad: 0x18,
                sr: 0xA6,
                firstwave: 0x09,
                gatetimer: 0x02,
                wt_len: 1,
                wt_wave: [0x21, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
                ..Default::default()
            },
            filter: FilterSpec::default(),
            detune_cents: 0.0,
            vol: 15,
        };
        let seq_note = SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 0.25,
            midi_pitch: 60,
            velocity_dyn: 0.9,
            channel: 0,
            tier_index: 0,
        };
        let (sid_pcm, voices) = crate::sid_model::render_sidfont_sequence_stereo_with_voices(
            &[tier],
            &[layer],
            &[seq_note],
            crate::sid_model::SidSequenceRenderConfig {
                total_sec: 0.70,
                is_6581: false,
                multispeed: 1,
                aa_decimation: false,
                sample_rate: 44100,
            },
        );
        assert!(sid_pcm.len() > 20000);
        assert!(sid_pcm.iter().any(|&v| v.abs() > 0.01));
        assert_eq!(voices.len(), 3);
        assert!(!voices[0].is_empty(), "active voice 0 should have real samples");
        assert!(voices[0].iter().any(|&s| s.abs() > 500), "voice 0 should contain audible waveform");
        assert!(voices[1].iter().all(|&s| s == 0), "unused voice 1 should be silent");
    }

    #[test]
    fn ffi_load_midi_preview_validates_ctrls_pointer_and_accepts_valid_ctrls() {
        let _guard = audio_player::AudioTestGuard::new(false);
        let note = MidiPreviewNote {
            start_sec: 0.0,
            dur_sec: 0.25,
            channel: 0,
            pitch: 60,
            vel: 100,
            prog: 0,
        };
        let ctrl = MidiPreviewCtrl {
            time_sec: 0.0,
            channel: 0,
            kind: audio_player::MIDI_CTRL_KIND_CC,
            number: 7,
            value: 64,
        };
        unsafe {
            let n_ok = chipforge_audio_load_midi_preview(std::ptr::null(), &note, 1, &ctrl, 1, 44100);
            assert!(n_ok > 10000);
            // Null ctrls with zero length is valid (no controller events).
            let n_empty_ctrls = chipforge_audio_load_midi_preview(std::ptr::null(), &note, 1, std::ptr::null(), 0, 44100);
            assert!(n_empty_ctrls > 10000);
            // Null ctrls with non-zero length is rejected safely.
            let n_null = chipforge_audio_load_midi_preview(std::ptr::null(), &note, 1, std::ptr::null(), 1, 44100);
            assert_eq!(n_null, 0);
            // u32-aligned backing buffer guarantees +1 byte offset is unaligned for align_of::<MidiPreviewCtrl>() == 4.
            let words = [0u32; (std::mem::size_of::<MidiPreviewCtrl>() / 4) + 2];
            let unaligned = (words.as_ptr() as *const u8).add(1) as *const MidiPreviewCtrl;
            let n_unaligned = chipforge_audio_load_midi_preview(std::ptr::null(), &note, 1, unaligned, 1, 44100);
            assert_eq!(n_unaligned, 0);
        }
    }

    fn genome_to_hex(g: &SidGenome) -> String {
        let bytes = unsafe {
            std::slice::from_raw_parts(
                g as *const SidGenome as *const u8,
                std::mem::size_of::<SidGenome>(),
            )
        };
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    #[test]
    fn test_bit_identity_guard_default_options() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        type BitIdentityCase<'a> = (i32, &'a [i32], f32, bool, i32, u64, usize);
        let cases: [BitIdentityCase<'_>; 3] = [
            (0, &[48, 60, 72], 0.70, false, 1, 1364, 140),
            (24, &[48, 60, 72], 0.45, true, 1, 1388, 140),
            (52, &[60], 0.70, false, 2, 1416, 140),
        ];
        for (idx, &(prog, pitches, gate, is_6581, ms, task_seed, iters)) in cases.iter().enumerate() {
            let sr = 22050u32;
            let total_sec = gate + 0.25;
            let mut wavs = Vec::new();
            let mut samples = Vec::new();
            let mut ref_feats = Vec::new();
            for &p in pitches {
                let wav = render_fallback_probe(&[prog], p, gate, total_sec, sr, false);
                ref_feats.push(compute_audio_features(&wav, sr, p, Some(gate as f64), 1.0));
                wavs.push(wav);
                samples.push(NoteSample { midi_pitch: p, gate_sec: gate, velocity_dyn: 0.8 });
            }
            let mut seed_g = SidGenome {
                ad: 0x19,
                sr: 0xA8,
                wt_len: 2,
                ..SidGenome::default()
            };
            seed_g.wt_wave[0] = 0x41;
            seed_g.wt_wave[1] = 0x21;
            let renderer = FastGt2SidRenderer::new(sr, is_6581, ms);

            let (init_old, best_old, g_old) = optimize_instrument_sa(
                &samples,
                &ref_feats,
                &seed_g,
                None,
                crate::autotune::InstrumentSaConfig {
                    iterations: iters,
                    task_seed,
                    voices_mode: 1,
                    multispeed: ms,
                    brightness: 0.0,
                },
                &renderer,
            );
            let (init_ex, best_ex, g_ex) = optimize_instrument_sa_ex(
                &samples, &ref_feats, &seed_g, None, iters, task_seed, 1, ms, 0.0, &renderer, &SearchOptions::default(),
            );
            assert!(
                init_old.is_finite() && best_old.is_finite() && best_old <= init_old,
                "case {idx} invalid optimization loss: init={init_old} best={best_old}"
            );

            assert_eq!(init_ex.to_bits(), init_old.to_bits(), "case {idx} init_ex vs old");
            assert_eq!(best_ex.to_bits(), best_old.to_bits(), "case {idx} best_ex vs old");
            assert_eq!(genome_to_hex(&g_ex), genome_to_hex(&g_old), "case {idx} hex_ex vs old");

            // Also verify FFI chipforge_optimize_instrument_ex with null opts reproduces bit-identical output
            let wav_ptrs: Vec<*const f32> = wavs.iter().map(|w| w.as_ptr()).collect();
            let wav_lens: Vec<usize> = wavs.iter().map(|w| w.len()).collect();
            let mut ffi_g = SidGenome::default();
            let mut ffi_init = 0.0f32;
            let mut ffi_best = 0.0f32;
            let rc = unsafe {
                chipforge_optimize_instrument_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &seed_g,
                    std::ptr::null(),
                    iters as u32,
                    task_seed,
                    1,
                    sr,
                    if is_6581 { 1 } else { 0 },
                    ms,
                    0.0,
                    &mut ffi_g,
                    &mut ffi_init,
                    &mut ffi_best,
                    std::ptr::null(),
                )
            };
            assert_eq!(rc, 0);
            assert_eq!(ffi_init.to_bits(), init_old.to_bits(), "case {idx} ffi init");
            assert_eq!(ffi_best.to_bits(), best_old.to_bits(), "case {idx} ffi best");
            assert_eq!(genome_to_hex(&ffi_g), genome_to_hex(&g_old), "case {idx} ffi hex");
        }
    }

    #[test]
    fn test_extended_search_determinism_across_thread_counts() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let sr = 22050u32;
        let gate = 0.70f32;
        let wav = render_fallback_probe(&[40], 60, gate, gate + 0.25, sr, false);
        let ref_feat = compute_audio_features(&wav, sr, 60, Some(gate as f64), 1.0);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let seed_g = SidGenome::default();
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let opts = SearchOptions {
            max_wt_rows: 12,
            allow_wt_loop: 1,
            allow_noise_chiff_crisp: 1,
            enable_cmd_setad_setsr: 1,
            enable_cmd_porta: 0,
            enable_wave_alternation: 1,
            wildcard_pct: 15,
            restarts: 4,
            population: 8,
            parallel_restarts: 1,
            sweep_counts_in_budget: 0,
            polish_pct: 25,
            ..SearchOptions::default()
        };

        let pool1 = rayon::ThreadPoolBuilder::new().num_threads(1).build().unwrap();
        let pool16 = rayon::ThreadPoolBuilder::new().num_threads(16).build().unwrap();

        let (init1, best1, g1) = pool1.install(|| {
            optimize_instrument_sa_ex(
                &[sample], std::slice::from_ref(&ref_feat), &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });
        let (init16, best16, g16) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], std::slice::from_ref(&ref_feat), &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });
        let (_init16_b, best16_b, g16_b) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], std::slice::from_ref(&ref_feat), &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts,
            )
        });
        let opts_inline = SearchOptions {
            max_inner_threads: 1,
            ..opts
        };
        let (init16_inline, best16_inline, g16_inline) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat], &seed_g, None, 120, 4242, 1, 1, 0.0, &renderer, &opts_inline,
            )
        });

        assert_eq!(init1.to_bits(), init16.to_bits());
        assert_eq!(best1.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16));
        assert_eq!(best16.to_bits(), best16_b.to_bits());
        assert_eq!(genome_to_hex(&g16), genome_to_hex(&g16_b));
        assert_eq!(init16_inline.to_bits(), init16.to_bits());
        assert_eq!(best16_inline.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g16_inline), genome_to_hex(&g16));
        assert!(best1 <= init1);
    }

    #[test]
    fn test_setsr_invariant_and_loop_pitch_loss() {
        use rand::rngs::SmallRng;
        use rand::SeedableRng;

        let opts = SearchOptions {
            max_wt_rows: 10,
            enable_cmd_setad_setsr: 1,
            allow_wt_loop: 1,
            enable_wave_alternation: 1,
            ..SearchOptions::default()
        };
        let mut rng = SmallRng::seed_from_u64(999);
        let mut g = SidGenome {
            sr: 0xA6,
            ..SidGenome::default()
        };
        for step in 0..250 {
            let temp = if step % 2 == 0 { 0.8 } else { 0.25 };
            g = crate::autotune::mutate_genome_ex(&g, &mut rng, temp, 1, &opts);
            let base_s = (g.sr >> 4) & 0x0F;
            let n = (g.wt_len as usize).min(16);
            for i in 0..n {
                if g.wt_wave[i] == 0xF6 {
                    let cmd_s = (g.wt_note[i] >> 4) & 0x0F;
                    let safe_max = if base_s >= 2 { (base_s / 2).min(4) } else { 0 };
                    assert!(
                        cmd_s <= safe_max,
                        "0xF6 sustain nibble {cmd_s} exceeded safe_max_s={safe_max} for S={base_s}"
                    );
                }
                if g.wt_loop >= 0 && i >= (g.wt_loop as usize) {
                    assert!(
                        g.wt_wave[i] != 0xF5 && g.wt_wave[i] != 0xF6,
                        "0xF5/0xF6 command at index {i} forbidden inside wt_loop={}",
                        g.wt_loop
                    );
                }
            }
        }

        // Loop pitch loss test: +0/+12 shimmer loop should have pitch_loss=0 (ignored by loop check),
        // while +12/+12 transposed loop should still be penalized, and 0xF5/0xF6 ignored.
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g_shimmer = SidGenome {
            wt_len: 4,
            wt_loop: 0,
            ..SidGenome::default()
        };
        g_shimmer.wt_wave[..4].copy_from_slice(&[0x41, 0x02, 0x41, 0x02]);
        g_shimmer.wt_note[..4].copy_from_slice(&[0x00, 0x80, 0x0C, 0x80]);

        let mut g_transposed = g_shimmer;
        g_transposed.wt_note[0] = 0x0C;

        let (w_s, p_s) = renderer.synthesize_genome(&g_shimmer, crate::sid_model::SynthNoteParams::new(60, 0.4, 1.0, 1), None, true);
        let f_s = compute_audio_features(&w_s, 22050, 60, Some(0.4), p_s);
        let loss_shimmer_self = compute_patch_loss(
            std::slice::from_ref(&f_s),
            std::slice::from_ref(&f_s),
            &g_shimmer,
            &[1.0],
            0.0,
        );
        let loss_transposed = compute_patch_loss(
            std::slice::from_ref(&f_s),
            std::slice::from_ref(&f_s),
            &g_transposed,
            &[1.0],
            0.0,
        );
        assert!(loss_shimmer_self < 1e-6, "grounded +0/+12 shimmer should have ~0 self loss, got {loss_shimmer_self}");
        assert!(loss_transposed > 0.8, "permanently +12 transposed loop should still be penalized, got {loss_transposed}");
    }

    #[test]
    fn test_loss_sample_rate_invariance() {
        let pitches = [48, 60, 72];
        let gate = 0.70f32;
        let mut g = SidGenome {
            ad: 0x14,
            sr: 0xB8,
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x21;

        let mut losses = Vec::new();
        for &sr in &[22050u32, 32000u32, 48000u32] {
            let renderer = FastGt2SidRenderer::new(sr, false, 1);
            let mut ref_feats = Vec::new();
            let mut cand_feats = Vec::new();
            let mut samples = Vec::new();
            for &p in &pitches {
                let wav = render_fallback_probe(&[81], p, gate, gate + 0.25, sr, false);
                ref_feats.push(compute_audio_features(&wav, sr, p, Some(gate as f64), 1.0));
                let (wc, ep) = renderer.synthesize_genome(&g, crate::sid_model::SynthNoteParams::new(p, gate as f64, 0.8, 1), None, true);
                cand_feats.push(compute_audio_features(&wc, sr, p, Some(gate as f64), ep));
                samples.push(NoteSample { midi_pitch: p, gate_sec: gate, velocity_dyn: 0.8 });
            }
            let l = crate::autotune::eval_single_genome(&g, &samples, &ref_feats, None, 1, 0.0, &renderer);
            println!(
                "SR={sr} loss={l:.4} | cand[1] rise_ms={:.2} post_flux_rms={:.4} sust_c={:.3} hf_erb={:.3} interharm={:.4}",
                cand_feats[1].onset_rise_ms, cand_feats[1].onset_post_flux_rms,
                cand_feats[1].sust_centroid, cand_feats[1].sust_erb[23], cand_feats[1].interharm_ratio
            );
            losses.push((sr, l));
        }
        let l22 = losses[0].1;
        let l32 = losses[1].1;
        let l48 = losses[2].1;
        let max_d32 = (l32 - l22).abs();
        let max_d48 = (l48 - l22).abs();
        let rel_tol = 0.06f32 * l22.max(l48).max(1.0);
        assert!(
            max_d32 <= rel_tol && max_d48 <= rel_tol,
            "loss should stay consistent across sample rates (22k={l22}, 32k={l32}, 48k={l48}, tol={rel_tol:.4})"
        );
    }

    #[test]
    fn test_trim_preroll_silence_and_onset_align_loss() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome {
            ad: 0x06,
            sr: 0xC6,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x21;

        let gate = 0.40f32;
        let (clean_wav, _) = renderer.synthesize_genome(&target_g, crate::sid_model::SynthNoteParams::new(60, gate as f64, 1.0, 1), None, true);
        let pre_zeros = (0.015 * sr as f64).round() as usize; // 15 ms pre-roll
        let mut padded_wav = vec![0.0f32; pre_zeros];
        padded_wav.extend_from_slice(&clean_wav);

        let trimmed = trim_preroll_silence(&padded_wav, sr);
        let lead = (0.001 * sr as f64).round() as usize;
        assert!(
            trimmed.len() <= padded_wav.len() - pre_zeros + lead + 4,
            "expected ~14ms trimmed from 15ms pre-roll (orig={}, trimmed={})",
            padded_wav.len(),
            trimmed.len()
        );
        assert!(trimmed.len() >= clean_wav.len());

        // Slow linear ramp (0 -> 1 over 180 ms) must NOT be stripped
        let ramp_n = (0.180 * sr as f64) as usize;
        let pure_ramp: Vec<f32> = (0..ramp_n).map(|i| (i as f32) / (ramp_n as f32)).collect();
        let pure_trimmed = trim_preroll_silence(&pure_ramp, sr);
        assert_eq!(pure_trimmed.len(), pure_ramp.len(), "pure slow linear ramp should not be trimmed");

        // Modulated 440 Hz sine * 180 ms linear ramp preserves >99% of attack (< 2ms lead-in adjustment)
        let slow_ramp: Vec<f32> = (0..ramp_n)
            .map(|i| {
                let t = i as f32 / sr as f32;
                let env = (i as f32) / (ramp_n as f32);
                env * (2.0 * std::f32::consts::PI * 440.0 * t).sin()
            })
            .collect();
        let ramp_trimmed = trim_preroll_silence(&slow_ramp, sr);
        assert!(
            ramp_trimmed.len() + ((0.002 * sr as f64) as usize) >= slow_ramp.len(),
            "slow modulated linear ramp should not be stripped (orig={}, trimmed={})",
            slow_ramp.len(),
            ramp_trimmed.len()
        );

        // Verify FFI enable_onset_align=1 recovers much lower loss on 45ms zero-padded ref
        let pre_zeros_loss = (0.045 * sr as f64).round() as usize;
        let mut padded_loss_wav = vec![0.0f32; pre_zeros_loss];
        padded_loss_wav.extend_from_slice(&clean_wav);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 1.0 };
        let seed_g = SidGenome { ad: 0x36, sr: 0x86, ..SidGenome::default() };
        let ptrs = [padded_loss_wav.as_ptr()];
        let lens = [padded_loss_wav.len()];
        let opts_no = SearchOptions { polish_pct: 25, sweep_counts_in_budget: 0, ..SearchOptions::default() };
        let opts_yes = SearchOptions { enable_onset_align: 1, ..opts_no };
        let mut out_no = SidGenome::default();
        let mut out_yes = SidGenome::default();
        let mut init_no = 0.0f32;
        let mut best_no = 0.0f32;
        let mut init_yes = 0.0f32;
        let mut best_yes = 0.0f32;

        unsafe {
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    80, 1364, 1, sr, 0, 1, 0.0, &mut out_no, &mut init_no, &mut best_no, &opts_no
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    80, 1364, 1, sr, 0, 1, 0.0, &mut out_yes, &mut init_yes, &mut best_yes, &opts_yes
                ),
                0
            );
        }
        assert!(
            best_yes < best_no * 0.85,
            "onset alignment should substantially lower loss on 45ms zero-padded reference (unaligned={best_no}, aligned={best_yes})"
        );
    }

    #[test]
    fn test_generate_analytical_seeds_valid_and_diverse() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome {
            ad: 0x17,
            sr: 0xB6,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x41;
        target_g.pt_init = 0x0380;

        let (wav, peak) = renderer.synthesize_genome(&target_g, crate::sid_model::SynthNoteParams::new(60, 0.70, 0.8, 1), None, true);
        let feat = compute_audio_features(&wav, sr, 60, Some(0.70), peak);
        let seed_g = SidGenome::default();
        let seeds = crate::autotune::generate_analytical_seeds(&seed_g, &[feat], 1);

        assert!(seeds.len() >= 6, "expected at least 6 analytical seeds, got {}", seeds.len());
        let mut unique_waves = std::collections::HashSet::new();
        let mut unique_pws = std::collections::HashSet::new();
        for g in &seeds {
            assert!(g.wt_len >= 1 && g.wt_len <= 16);
            assert!(((g.ad >> 4) & 0x0F) <= 11);
            assert!(g.pt_init >= 0x0200 && g.pt_init <= 0x08C0, "pt_init out of range: 0x{:04X}", g.pt_init);
            unique_waves.insert(g.wt_wave[0]);
            unique_pws.insert(g.pt_init);
        }
        assert!(unique_waves.len() >= 4, "expected >= 4 distinct waveforms in analytical seeds");
        assert!(unique_pws.len() >= 2, "expected >= 2 distinct pulse widths in analytical seeds");
    }

    #[test]
    fn test_coordinate_descent_polish_monotonic_and_deterministic() {
        let sr = 22050u32;
        let gate = 0.50f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut target_g = SidGenome {
            ad: 0x16,
            sr: 0xB5,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x41;
        target_g.pt_init = 0x0340;
        target_g.pt_lfo_ticks = 24;
        target_g.pt_lfo_speed = 8;

        let (ref_wav, ref_peak) = renderer.synthesize_genome(&target_g, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(gate as f64), ref_peak);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };

        let mut bad_seed = SidGenome {
            ad: 0x5A,
            sr: 0x3C,
            ..SidGenome::default()
        };
        bad_seed.wt_wave[0] = 0x41;
        bad_seed.pt_init = 0x0780;

        let opts_no_cp = SearchOptions {
            max_wt_rows: 8,
            allow_wt_loop: 1,
            enable_analytical_seeds: 1,
            population: 8,
            restarts: 2,
            parallel_restarts: 1,
            sweep_counts_in_budget: 0,
            ..SearchOptions::default()
        };
        let opts_cp = SearchOptions {
            enable_coord_polish: 1,
            ..opts_no_cp
        };

        let (_, best_no_cp, _) = optimize_instrument_sa_ex(
            &[sample], std::slice::from_ref(&ref_feat), &bad_seed, None, 60, 777, 1, 1, 0.0, &renderer, &opts_no_cp,
        );

        let pool1 = rayon::ThreadPoolBuilder::new().num_threads(1).build().unwrap();
        let pool16 = rayon::ThreadPoolBuilder::new().num_threads(16).build().unwrap();

        let (init1, best1, g1) = pool1.install(|| {
            optimize_instrument_sa_ex(
                &[sample], std::slice::from_ref(&ref_feat), &bad_seed, None, 60, 777, 1, 1, 0.0, &renderer, &opts_cp,
            )
        });
        let (init16, best16, g16) = pool16.install(|| {
            optimize_instrument_sa_ex(
                &[sample], &[ref_feat], &bad_seed, None, 60, 777, 1, 1, 0.0, &renderer, &opts_cp,
            )
        });

        assert!(best1 <= best_no_cp + 1e-7, "coord polish must match or improve loss ({best1} vs {best_no_cp})");
        assert!(best1 <= init1);
        assert_eq!(init1.to_bits(), init16.to_bits());
        assert_eq!(best1.to_bits(), best16.to_bits());
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16));
    }

    #[test]
    fn test_search_options_rejects_mismatched_struct_size() {
        #[repr(C)]
        struct OldSearchOptions16 {
            struct_size: u32,
            max_wt_rows: u8,
            allow_wt_loop: u8,
            allow_noise_chiff_crisp: u8,
            enable_cmd_setad_setsr: u8,
            enable_cmd_porta: u8,
            enable_wave_alternation: u8,
            wildcard_pct: u8,
            restarts: u8,
            population: u8,
            parallel_restarts: u8,
            sweep_counts_in_budget: u8,
            polish_pct: u8,
        }
        #[repr(C)]
        struct OldSearchOptions20 {
            struct_size: u32,
            max_wt_rows: u8,
            allow_wt_loop: u8,
            allow_noise_chiff_crisp: u8,
            enable_cmd_setad_setsr: u8,
            enable_cmd_porta: u8,
            enable_wave_alternation: u8,
            wildcard_pct: u8,
            restarts: u8,
            population: u8,
            parallel_restarts: u8,
            sweep_counts_in_budget: u8,
            polish_pct: u8,
            enable_onset_align: u8,
            enable_analytical_seeds: u8,
            enable_coord_polish: u8,
            _trailing_pad_poison: u8,
        }
        assert_eq!(std::mem::size_of::<OldSearchOptions16>(), 16);
        assert_eq!(std::mem::size_of::<OldSearchOptions20>(), 20);
        assert_eq!(std::mem::size_of::<SearchOptions>(), 32);

        let sr = 22050u32;
        let gate = 0.70f32;
        let wav = render_fallback_probe(&[0], 60, gate, gate + 0.25, sr, false);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let seed_g = SidGenome {
            ad: 0x19,
            sr: 0xA8,
            wt_len: 2,
            wt_wave: [0x41, 0x21, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            ..SidGenome::default()
        };
        let old_opts = OldSearchOptions16 {
            struct_size: 16,
            max_wt_rows: 5,
            allow_wt_loop: 0,
            allow_noise_chiff_crisp: 0,
            enable_cmd_setad_setsr: 0,
            enable_cmd_porta: 0,
            enable_wave_alternation: 0,
            wildcard_pct: 0,
            restarts: 3,
            population: 1,
            parallel_restarts: 0,
            sweep_counts_in_budget: 1,
            polish_pct: 25,
        };
        let old_opts_20 = OldSearchOptions20 {
            struct_size: 20,
            max_wt_rows: 5,
            allow_wt_loop: 0,
            allow_noise_chiff_crisp: 0,
            enable_cmd_setad_setsr: 0,
            enable_cmd_porta: 0,
            enable_wave_alternation: 0,
            wildcard_pct: 0,
            restarts: 3,
            population: 1,
            parallel_restarts: 0,
            sweep_counts_in_budget: 1,
            polish_pct: 25,
            enable_onset_align: 0,
            enable_analytical_seeds: 0,
            enable_coord_polish: 0,
            _trailing_pad_poison: 0xA5,
        };
        let exact_opts = SearchOptions::default();

        let ptrs = [wav.as_ptr()];
        let lens = [wav.len()];
        let mut g_null = SidGenome::default();
        let mut g_exact = SidGenome::default();
        let mut g_bad = SidGenome::default();
        let mut init_null = 0.0f32;
        let mut best_null = 0.0f32;
        let mut init_exact = 0.0f32;
        let mut best_exact = 0.0f32;

        unsafe {
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_null, &mut init_null, &mut best_null, std::ptr::null()
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_exact, &mut init_exact, &mut best_exact,
                    &exact_opts
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_bad, std::ptr::null_mut(), std::ptr::null_mut(),
                    &old_opts as *const OldSearchOptions16 as *const SearchOptions
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &seed_g, std::ptr::null(),
                    140, 1364, 1, sr, 0, 1, 0.0, &mut g_bad, std::ptr::null_mut(), std::ptr::null_mut(),
                    &old_opts_20 as *const OldSearchOptions20 as *const SearchOptions
                ),
                -1
            );
        }
        assert_eq!(init_null.to_bits(), init_exact.to_bits());
        assert_eq!(best_null.to_bits(), best_exact.to_bits());
        assert_eq!(genome_to_hex(&g_null), genome_to_hex(&g_exact));
    }

    #[test]
    fn test_aa_decimation_dc_gain_and_cross_rate_hf_consistency() {
        use crate::resid_fp::SidFpSingleVoice;

        // 1. Low-frequency amplitude (DC gain = 1.0) on SidFpSingleVoice & FastGt2SidRenderer
        let mut sid_box = SidFpSingleVoice::new_ex(false, 24000, false);
        let mut sid_aa = SidFpSingleVoice::new_ex(false, 24000, true);
        for s in [&mut sid_box, &mut sid_aa] {
            s.env.write_attack_decay(0x00);
            s.env.write_sustain_release(0xF0);
            s.wave.write_freq(1800); // ~105 Hz
            s.write_control(0x11);   // Triangle
        }
        let mut sum_box = 0.0f64;
        let mut sum_aa = 0.0f64;
        let n_samp = 4800usize;
        for _ in 0..n_samp {
            let vb = sid_box.render_sample(false) as f64;
            let va = sid_aa.render_sample(false) as f64;
            sum_box += vb * vb;
            sum_aa += va * va;
        }
        let rms_box = (sum_box / n_samp as f64).sqrt();
        let rms_aa = (sum_aa / n_samp as f64).sqrt();
        let gain_diff_db = (20.0 * (rms_aa / rms_box.max(1e-9)).log10()).abs();
        assert!(
            gain_diff_db < 0.5,
            "AA decimator low-freq RMS should match boxcar within <0.5 dB (diff={gain_diff_db:.3} dB)"
        );

        // Verify reset() zeroes AA filter state cleanly
        sid_aa.reset();
        let after_reset = sid_aa.render_sample(false).abs();
        assert!(after_reset < 1e-4, "expected near-zero after reset, got {after_reset}");

        // 2. Cross-rate discrepancy (24 kHz vs 48 kHz) on 8580 sawtooth (0x21) & pulse (0x41)
        let r24 = FastGt2SidRenderer::new(24000, false, 1);
        let r48 = FastGt2SidRenderer::new(48000, false, 1);

        for &wave in &[0x21u8, 0x41u8] {
            let mut g = SidGenome {
                ad: 0x09,
                sr: 0xE8,
                wt_len: 1,
                ..SidGenome::default()
            };
            g.wt_wave[0] = wave;
            g.pt_init = 0x0380;
            g.pt_lfo_speed = 0;

            let (w24_box, p24_box) = r24.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(72, 0.50, 1.0, 1), None, true, false);
            let (w48_box, p48_box) = r48.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(72, 0.50, 1.0, 1), None, true, false);
            let f24_box = compute_audio_features(&w24_box, 24000, 72, Some(0.50), p24_box);
            let f48_box = compute_audio_features(&w48_box, 48000, 72, Some(0.50), p48_box);
            let loss_box = compute_patch_loss(std::slice::from_ref(&f48_box), std::slice::from_ref(&f24_box), &g, &[1.0], 0.0);

            let (w24_aa, p24_aa) = r24.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(72, 0.50, 1.0, 1), None, true, true);
            let (w48_aa, p48_aa) = r48.synthesize_genome_ex(&g, crate::sid_model::SynthNoteParams::new(72, 0.50, 1.0, 1), None, true, true);
            let f24_aa = compute_audio_features(&w24_aa, 24000, 72, Some(0.50), p24_aa);
            let f48_aa = compute_audio_features(&w48_aa, 48000, 72, Some(0.50), p48_aa);
            let loss_aa = compute_patch_loss(std::slice::from_ref(&f48_aa), std::slice::from_ref(&f24_aa), &g, &[1.0], 0.0);

            let erb22_diff_box = (f48_box.sust_erb[22] - f24_box.sust_erb[22]).abs();
            let erb22_diff_aa = (f48_aa.sust_erb[22] - f24_aa.sust_erb[22]).abs();
            let erb23_diff_box = (f48_box.sust_erb[23] - f24_box.sust_erb[23]).abs();
            let erb23_diff_aa = (f48_aa.sust_erb[23] - f24_aa.sust_erb[23]).abs();
            let hf_err_box: f32 = (18..24).map(|b| (f48_box.sust_erb[b] - f24_box.sust_erb[b]).abs()).sum::<f32>() / 6.0;
            let hf_err_aa: f32 = (18..24).map(|b| (f48_aa.sust_erb[b] - f24_aa.sust_erb[b]).abs()).sum::<f32>() / 6.0;
            println!(
                "wave=0x{wave:02X}: box(loss={loss_box:.4}, erb22={erb22_diff_box:.4}, erb23={erb23_diff_box:.4}, hf={hf_err_box:.4}, ih24={:.4}, ih48={:.4}, sc24={:.3}, sc48={:.3}, pf24={:.4}, pf48={:.4}) | AA(loss={loss_aa:.4}, erb22={erb22_diff_aa:.4}, erb23={erb23_diff_aa:.4}, hf={hf_err_aa:.4}, ih24={:.4}, ih48={:.4}, sc24={:.3}, sc48={:.3}, pf24={:.4}, pf48={:.4})",
                f24_box.interharm_ratio, f48_box.interharm_ratio, f24_box.sust_centroid, f48_box.sust_centroid, f24_box.onset_post_flux_rms, f48_box.onset_post_flux_rms,
                f24_aa.interharm_ratio, f48_aa.interharm_ratio, f24_aa.sust_centroid, f48_aa.sust_centroid, f24_aa.onset_post_flux_rms, f48_aa.onset_post_flux_rms,
            );
            assert!(
                hf_err_aa < hf_err_box * 0.50,
                "AA decimation should strongly reduce cross-rate 24k vs 48k HF discrepancy for 0x{wave:02X} (box={hf_err_box:.4}, aa={hf_err_aa:.4})"
            );
        }
    }

    #[test]
    fn test_two_stage_48k_polish_deterministic_and_monotonic() {
        let sr = 48000u32;
        let gate = 0.50f32;
        let renderer48 = FastGt2SidRenderer::new(sr, false, 1);

        let mut target_g = SidGenome {
            ad: 0x16,
            sr: 0xB5,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x41;
        target_g.pt_init = 0x0360;
        target_g.pt_lfo_ticks = 24;
        target_g.pt_lfo_speed = 6;

        let (ref_wav, _) = renderer48.synthesize_genome_ex(&target_g, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };

        let mut bad_seed = SidGenome {
            ad: 0x49,
            sr: 0x5A,
            ..SidGenome::default()
        };
        bad_seed.wt_wave[0] = 0x11;
        bad_seed.pt_init = 0x0740;

        let opts_48k = SearchOptions {
            max_wt_rows: 8,
            allow_wt_loop: 1,
            enable_analytical_seeds: 1,
            enable_coord_polish: 1,
            enable_aa_decimation: 1,
            enable_48k_polish: 1,
            population: 8,
            restarts: 2,
            parallel_restarts: 1,
            sweep_counts_in_budget: 0,
            ..SearchOptions::default()
        };

        let lens = [ref_wav.len()];

        let pool1 = rayon::ThreadPoolBuilder::new().num_threads(1).build().unwrap();
        let pool16 = rayon::ThreadPoolBuilder::new().num_threads(16).build().unwrap();

        let mut g1 = SidGenome::default();
        let mut init1 = 0.0f32;
        let mut best1 = 0.0f32;
        let mut g16 = SidGenome::default();
        let mut init16 = 0.0f32;
        let mut best16 = 0.0f32;

        pool1.install(|| unsafe {
            let ptrs = [ref_wav.as_ptr()];
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &bad_seed, std::ptr::null(),
                    80, 2026, 1, sr, 0, 1, 0.0, &mut g1, &mut init1, &mut best1, &opts_48k
                ),
                0
            );
        });
        pool16.install(|| unsafe {
            let ptrs = [ref_wav.as_ptr()];
            assert_eq!(
                chipforge_optimize_instrument_ex(
                    ptrs.as_ptr(), lens.as_ptr(), &sample, 1, &bad_seed, std::ptr::null(),
                    80, 2026, 1, sr, 0, 1, 0.0, &mut g16, &mut init16, &mut best16, &opts_48k
                ),
                0
            );
        });

        assert_eq!(init1.to_bits(), init16.to_bits(), "48k 2-stage init_loss determinism");
        assert_eq!(best1.to_bits(), best16.to_bits(), "48k 2-stage best_loss determinism");
        assert_eq!(genome_to_hex(&g1), genome_to_hex(&g16), "48k 2-stage genome determinism");
        assert!(best1 <= init1, "48k 2-stage polish must improve or preserve init_loss ({best1} <= {init1})");
        assert!(best1 < init1 * 0.5, "expected strong improvement on 48k AA target ({init1} -> {best1})");
    }

    #[test]
    fn test_anti_click_and_p95_envelope_penalizes_spiky_sustain() {
        let sr = 48000u32;
        let gate = 0.70f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_smooth = SidGenome {
            ad: 0x50,
            sr: 0xCC,
            pt_init: 0x0760,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_smooth.wt_wave[0] = 0x51;

        let mut g_spiky = g_smooth;
        g_spiky.wt_len = 5;
        g_spiky.wt_wave[..5].copy_from_slice(&[0x51, 0x07, 0x41, 0x01, 0x51]);
        g_spiky.wt_note[..5].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x80]);

        let ref_wav = render_fallback_probe(&[40], 60, gate, gate + 0.25, sr, false);
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(gate as f64), 1.0);

        let (w_smooth, ep_smooth) = renderer.synthesize_genome(&g_smooth, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);
        let (w_spiky, ep_spiky) = renderer.synthesize_genome(&g_spiky, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);

        let f_smooth = compute_audio_features(&w_smooth, sr, 60, Some(gate as f64), ep_smooth);
        let f_spiky = compute_audio_features(&w_spiky, sr, 60, Some(gate as f64), ep_spiky);

        let loss_smooth = compute_patch_loss(std::slice::from_ref(&ref_feat), std::slice::from_ref(&f_smooth), &g_smooth, &[0.8], 0.0);
        let loss_spiky = compute_patch_loss(&[ref_feat], std::slice::from_ref(&f_spiky), &g_spiky, &[0.8], 0.0);

        assert!(
            f_spiky.max_interior_spike > f_smooth.max_interior_spike + 0.10,
            "expected spiky sustain to trigger max_interior_spike ({:.3} vs smooth {:.3})",
            f_spiky.max_interior_spike, f_smooth.max_interior_spike
        );
        assert!(
            loss_spiky > loss_smooth + 0.15,
            "expected anti-click guard to strongly penalize 1-tick 0x41 glitch (spiky={loss_spiky:.4} vs smooth={loss_smooth:.4})"
        );
    }

    #[test]
    fn test_wt_invariants_delay_merge_loop_cmd_and_no_setsr_wrap() {
        use crate::autotune::mutate_genome_ex;
        use rand::rngs::SmallRng;
        use rand::SeedableRng;

        let renderer = FastGt2SidRenderer::new(48000, false, 1);

        // 1. Consecutive delays 0x04 + 0x08 collapse cleanly into 0x0C, and loop covering 0xF5/0xF6 is cleared.
        let mut g = SidGenome {
            sr: 0xAA,
            wt_len: 5,
            wt_loop: 1,
            ..SidGenome::default()
        };
        g.wt_wave[..5].copy_from_slice(&[0x41, 0x04, 0x08, 0xF6, 0x11]);
        g.wt_note[..5].copy_from_slice(&[0x00, 0x80, 0x80, 0x96, 0x80]);

        let opts = SearchOptions {
            max_wt_rows: 16,
            enable_cmd_setad_setsr: 1,
            allow_wt_loop: 1,
            ..SearchOptions::default()
        };
        let mut rng = SmallRng::seed_from_u64(42);
        for _ in 0..40 {
            let m = mutate_genome_ex(&g, &mut rng, 0.3, 1, &opts);
            let n = (m.wt_len as usize).min(16);
            for i in 0..n.saturating_sub(1) {
                if (0x01..=0x0F).contains(&m.wt_wave[i]) && (0x01..=0x0F).contains(&m.wt_wave[i + 1]) {
                    assert_ne!(m.wt_note[i + 1], 0x80, "consecutive pure delays should be merged: {:?}", &m.wt_wave[..n]);
                }
            }
            if m.wt_loop >= 0 {
                for &w in m.wt_wave.iter().take(n).skip(m.wt_loop as usize) {
                    assert!(w != 0xF5 && w != 0xF6, "loop includes 0xF5/0xF6");
                }
            }
        }

        // 2. Verify clamped 0xF6 at sr=0xAA never wraps to silence at velocity_dyn=0.50 (unlike unsafe s_cmd=9).
        let mut g_safe = SidGenome {
            ad: 0x14,
            sr: 0xAA,
            wt_len: 3,
            ..SidGenome::default()
        };
        g_safe.wt_wave[..3].copy_from_slice(&[0x41, 0x0C, 0xF6]);
        g_safe.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x46]); // safe s_cmd=4 <= min_s_floor=4
        let (wav_safe, _) = renderer.synthesize_genome(&g_safe, crate::sid_model::SynthNoteParams::new(60, 0.70, 0.50, 1), None, true);
        let tail = &wav_safe[(48000 * 55 / 100)..(48000 * 68 / 100)];
        let tail_rms = (tail.iter().map(|&x| x * x).sum::<f32>() / tail.len() as f32).sqrt();
        assert!(tail_rms > 0.05, "safe 0xF6 sustain wrapped/silenced at low velocity (tail_rms={tail_rms})");
    }

    #[test]
    fn test_organic_late_vibrato_and_early_decay_loss() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // 1. Steady-pitch decaying piano target vs adding late vibrato (`vib_delay=30`, `vib_shift=3`)
        let mut g_flat = SidGenome {
            ad: 0x16,
            sr: 0x46,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_flat.wt_wave[0] = 0x11;

        let mut g_late_vib = g_flat;
        g_late_vib.has_vib = 1;
        g_late_vib.vibdelay = 30;
        g_late_vib.vib_cmp = 8;
        g_late_vib.vib_shift = 3;

        let (w_ref_flat, ep_rf) = renderer.synthesize_genome(&g_flat, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);
        let f_ref_flat = compute_audio_features(&w_ref_flat, sr, 60, Some(gate as f64), ep_rf);
        let (w_cand_vib, ep_cv) = renderer.synthesize_genome(&g_late_vib, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);
        let f_cand_vib = compute_audio_features(&w_cand_vib, sr, 60, Some(gate as f64), ep_cv);

        assert!(
            f_cand_vib.max_win_vib_cents > f_ref_flat.max_win_vib_cents + 10.0,
            "sliding-window vibrato should detect late 0.60s vibrato ({:.1} vs {:.1})",
            f_cand_vib.max_win_vib_cents, f_ref_flat.max_win_vib_cents
        );
        let loss_flat_on_flat = compute_patch_loss(
            std::slice::from_ref(&f_ref_flat),
            std::slice::from_ref(&f_ref_flat),
            &g_flat,
            &[0.8],
            0.0,
        );
        let loss_latevib_on_flat = compute_patch_loss(
            std::slice::from_ref(&f_ref_flat),
            std::slice::from_ref(&f_cand_vib),
            &g_late_vib,
            &[0.8],
            0.0,
        );
        assert!(
            loss_latevib_on_flat > loss_flat_on_flat + 0.10,
            "steady target must naturally penalize unwanted late vibrato (late_vib={loss_latevib_on_flat:.4} vs flat={loss_flat_on_flat:.4})"
        );

        // On a vibrato reference, matching vibrato beats flat naturally
        let loss_flat_on_vib = compute_patch_loss(
            std::slice::from_ref(&f_cand_vib),
            std::slice::from_ref(&f_ref_flat),
            &g_flat,
            &[0.8],
            0.0,
        );
        let loss_latevib_on_vib = compute_patch_loss(
            std::slice::from_ref(&f_cand_vib),
            std::slice::from_ref(&f_cand_vib),
            &g_late_vib,
            &[0.8],
            0.0,
        );
        assert!(
            loss_latevib_on_vib < loss_flat_on_vib - 0.05,
            "vibrato target must naturally prefer matching vibrato (vib={loss_latevib_on_vib:.4} vs flat={loss_flat_on_vib:.4})"
        );

        // 2. Early attack-decay curve: exponential drop beats a 250 ms flat sustain plateau
        let mut g_plateau = SidGenome {
            ad: 0x12,
            sr: 0xA5,
            wt_len: 3,
            ..SidGenome::default()
        };
        g_plateau.wt_wave[..3].copy_from_slice(&[0x11, 0x0C, 0xF6]);
        g_plateau.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x19]);

        let mut g_exp = SidGenome {
            ad: 0x17,
            sr: 0x26,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_exp.wt_wave[0] = 0x11;

        let (w_exp, ep_e) = renderer.synthesize_genome(&g_exp, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);
        let f_exp = compute_audio_features(&w_exp, sr, 60, Some(gate as f64), ep_e);
        let (w_plat, ep_p) = renderer.synthesize_genome(&g_plateau, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true);
        let f_plat = compute_audio_features(&w_plat, sr, 60, Some(gate as f64), ep_p);

        let l_plat_vs_exp = compute_patch_loss(std::slice::from_ref(&f_exp), &[f_plat], &g_plateau, &[0.8], 0.0);
        assert!(l_plat_vs_exp > 0.15, "flat plateau must score poorly against decaying envelope ({l_plat_vs_exp:.4})");
    }

    #[test]
    fn test_refine_instrument_variants_preferred_filter_and_ringmod() {
        assert_eq!(std::mem::size_of::<InstrumentVariantsResult>(), 668);
        let sr = 48000u32;
        let gate = 0.70f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let opts = SearchOptions {
            enable_aa_decimation: 1,
            enable_coord_polish: 1,
            enable_onset_align: 1,
            ..SearchOptions::default()
        };

        // 1. LP-filtered Saw reference -> dry triangle winner should upgrade via filtered saw candidate
        let mut target_g = SidGenome {
            ad: 0x26,
            sr: 0xA6,
            wt_len: 1,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x21;
        let target_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x44,
            filt_res: 3,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };
        let (ref_wav, _) = renderer.synthesize_genome_ex(&target_g, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&target_f), true, true);
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(gate as f64), 1.0);

        let mut dry_winner = target_g;
        dry_winner.wt_wave[0] = 0x11; // un-filtered triangle dry approximation
        let var_res = refine_instrument_variants_ex(&dry_winner, &[sample], &[ref_feat], 1, 0.0, &renderer, &opts);
        assert_eq!(var_res.has_filtered_1v, 1, "expected preferred_filter to beat dry triangle ({} vs {})", var_res.filtered_1v_loss, var_res.dry_1v_loss);
        assert!(var_res.filtered_1v_loss < var_res.dry_1v_loss - 0.015);
        assert_eq!(var_res.filtered_1v_filter.filt_enabled, 1);

        // 2. Ringmod 0x15 bell target -> refine_instrument_variants_ex discovers 2v Ringmod variant
        let mut rm_target = SidGenome {
            ad: 0x09,
            sr: 0x25,
            wt_len: 1,
            ..SidGenome::default()
        };
        rm_target.wt_wave[0] = 0x15;
        rm_target.ring_mod_ratio = 2.0f32.powf(7.0 / 12.0);
        let (rm_wav, _) = renderer.synthesize_genome_ex(&rm_target, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let rm_feat = compute_audio_features(&rm_wav, sr, 60, Some(gate as f64), 1.0);
        let var_rm = refine_instrument_variants_ex(&dry_winner, &[sample], &[rm_feat], 1, 0.0, &renderer, &opts);
        assert_eq!(var_rm.has_2v, 1, "expected 2v variant for Ringmod target");
        assert_eq!(var_rm.v2_is_ringmod, 1, "expected Track A Ringmod/Sync to win for bell target");
        assert!(var_rm.v2_loss < var_rm.dry_1v_loss - 0.02);
    }

    #[test]
    fn test_violin_midnote_wave_switch_click_rejected() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Smooth Pulse Violin reference (bow attack + vibrato, zero mid-note waveform switch)
        let mut g_clean = SidGenome {
            ad: 0x8F,
            sr: 0x36,
            pt_init: 0x0580,
            has_vib: 1,
            vibdelay: 0,
            vib_cmp: 4,
            vib_shift: 4,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_clean.wt_wave[0] = 0x41;

        // v3-style 1-tick Saw+Pulse (0x61) glitch inside sustain: 41 -> delay 4 -> 41 -> delay 10 -> 61 -> 41
        let mut g_click = g_clean;
        g_click.wt_len = 6;
        g_click.wt_wave[..6].copy_from_slice(&[0x41, 0x04, 0x41, 0x0A, 0x61, 0x41]);
        g_click.wt_note[..6].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x00, 0x00]);

        let (w_ref, ep_r) = renderer.synthesize_genome_ex(&g_clean, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_ref = compute_audio_features(&w_ref, sr, 60, Some(gate as f64), ep_r);
        let (w_clk, ep_c) = renderer.synthesize_genome_ex(&g_click, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_clk = compute_audio_features(&w_clk, sr, 60, Some(gate as f64), ep_c);

        assert!(
            f_clk.max_interior_hf_erb_burst > f_ref.max_interior_hf_erb_burst + 0.018
                || f_clk.max_interior_hf_burst > f_ref.max_interior_hf_burst + 0.15,
            "1-tick 0x41->0x61->0x41 switch should elevate interior HF burst/ERB spike (erb_burst={:.4} vs {:.4}, hf_burst={:.4} vs {:.4})",
            f_clk.max_interior_hf_erb_burst, f_ref.max_interior_hf_erb_burst,
            f_clk.max_interior_hf_burst, f_ref.max_interior_hf_burst
        );
        let loss_clean = compute_patch_loss(
            std::slice::from_ref(&f_ref),
            std::slice::from_ref(&f_ref),
            &g_clean,
            &[0.8],
            0.0,
        );
        let loss_click = compute_patch_loss(&[compute_audio_features(&w_ref, sr, 60, Some(gate as f64), ep_r)], &[f_clk], &g_click, &[0.8], 0.0);
        assert!(
            loss_click > loss_clean + 0.10,
            "clean violin must decisively beat 1-tick 0x61 click (clean={loss_clean:.4} vs click={loss_click:.4})"
        );
    }

    #[test]
    fn test_bell_log_db_tail_and_2v_ringmod_discovery() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let sample = NoteSample { midi_pitch: 60, gate_sec: gate, velocity_dyn: 0.8 };
        let opts = SearchOptions {
            enable_aa_decimation: 1,
            enable_coord_polish: 1,
            enable_onset_align: 1,
            ..SearchOptions::default()
        };

        // Long-ringing metallic 0x15 Ringmod bell target (octave + fifth ratio)
        let mut bell_ref_g = SidGenome {
            ad: 0x0A,
            sr: 0x2A,
            wt_len: 1,
            ..SidGenome::default()
        };
        bell_ref_g.wt_wave[0] = 0x15;
        bell_ref_g.wt_note[0] = 0x0C;
        bell_ref_g.ring_mod_ratio = 2.0f32.powf(7.0 / 12.0);
        let (bell_wav, _) = renderer.synthesize_genome_ex(&bell_ref_g, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let bell_feat = compute_audio_features(&bell_wav, sr, 60, Some(gate as f64), 1.0);

        // Prematurely dying dry patch (D=4, F6:09 -> dead silent at ~0.45s like v3 prog 14)
        let mut short_dry = SidGenome {
            ad: 0x14,
            sr: 0xC9,
            wt_len: 3,
            ..SidGenome::default()
        };
        short_dry.wt_wave[..3].copy_from_slice(&[0x51, 0x0D, 0xF6]);
        short_dry.wt_note[..3].copy_from_slice(&[0x00, 0x80, 0x09]);
        let (short_wav, ep_s) = renderer.synthesize_genome_ex(&short_dry, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let short_feat = compute_audio_features(&short_wav, sr, 60, Some(gate as f64), ep_s);
        let short_loss = compute_patch_loss(std::slice::from_ref(&bell_feat), &[short_feat], &short_dry, &[0.8], 0.0);
        assert!(short_loss > 0.60, "prematurely cut-off bell must have high loss due to log-dB tail deficit ({short_loss:.4})");

        let var_res = refine_instrument_variants_ex(&short_dry, &[sample], &[bell_feat], 1, 0.0, &renderer, &opts);
        assert_eq!(var_res.has_2v, 1, "expected 2v Ringmod bell discovery even from short-decay dry winner");
        assert_eq!(var_res.v2_is_ringmod, 1);
        assert!(var_res.v2_loss < var_res.dry_1v_loss - 0.15, "2v RM loss ({:.4}) should strongly beat short dry ({:.4})", var_res.v2_loss, var_res.dry_1v_loss);
    }

    #[test]
    fn test_hard_sync_keeps_fundamental_pitch_locked_and_penalizes_detune() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Hard Sync (0x13) with rm_ratio=1.382 at C4 (midi 60 -> 261.63 Hz):
        // With mod_wave=f0 and carrier=f0*1.382, fundamental periodicity MUST stay anchored at C4 (<= 0.5 st).
        let mut g_sync = SidGenome {
            ad: 0x0A,
            sr: 0x8A,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_sync.wt_wave[0] = 0x13;
        g_sync.wt_note[0] = 0x00;
        g_sync.ring_mod_ratio = 1.382;
        let (w_sync, ep_s) = renderer.synthesize_genome_ex(&g_sync, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_sync = compute_audio_features(&w_sync, sr, 60, Some(gate as f64), ep_s);
        let chroma_err_sync = (f_sync.tonal_pitch_st.rem_euclid(12.0))
            .min(12.0 - f_sync.tonal_pitch_st.rem_euclid(12.0));
        assert!(
            chroma_err_sync <= 0.50,
            "Hard-Sync 0x13 with ratio=1.382 must stay pitch-locked to C4 chroma (tonal_pitch_st={:.2}, err={:.2})",
            f_sync.tonal_pitch_st, chroma_err_sync
        );

        // Verify organic chroma pitch penalty rejects an out-of-key +5.6 st shifted tone against C4 ref
        let mut g_c4 = SidGenome {
            ad: 0x0A,
            sr: 0x8A,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_c4.wt_wave[0] = 0x11;
        let (w_c4, ep_c4) = renderer.synthesize_genome_ex(&g_c4, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_c4 = compute_audio_features(&w_c4, sr, 60, Some(gate as f64), ep_c4);
        let (w_fs4, ep_fs4) = renderer.synthesize_genome_ex(&g_c4, crate::sid_model::SynthNoteParams::new(66, gate as f64, 0.8, 1), None, true, true);
        let f_fs4 = compute_audio_features(&w_fs4, sr, 60, Some(gate as f64), ep_fs4);
        let l_in_tune = compute_patch_loss(std::slice::from_ref(&f_c4), std::slice::from_ref(&f_c4), &g_c4, &[0.8], 0.0);
        let l_detuned = compute_patch_loss(&[f_c4], &[f_fs4], &g_c4, &[0.8], 0.0);
        assert!(
            l_detuned > l_in_tune + 0.50,
            "tritone-shifted tone must incur strong organic chroma pitch penalty (detuned={l_detuned:.4} vs in_tune={l_in_tune:.4})"
        );
    }

    #[test]
    fn test_fast_fm_gargle_penalized_vs_slow_vibrato() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_slow = SidGenome {
            ad: 0x4E,
            sr: 0xE8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_slow.wt_wave[0] = 0x41;
        g_slow.has_vib = 1;
        g_slow.vibdelay = 10;
        g_slow.vib_cmp = 6; // ~4.17 Hz musical vibrato
        g_slow.vib_shift = 4;

        let mut g_gargle = g_slow;
        g_gargle.vib_cmp = 0; // ~12.5 Hz rapid FM gargle
        g_gargle.vib_shift = 2; // ±25 cents/tick

        let mut g_flat = g_slow;
        g_flat.has_vib = 0;
        g_flat.vibdelay = 0;

        let (w_slow, ep_s) = renderer.synthesize_genome_ex(&g_slow, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_slow = compute_audio_features(&w_slow, sr, 60, Some(gate as f64), ep_s);
        let (w_gar, ep_g) = renderer.synthesize_genome_ex(&g_gargle, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_gar = compute_audio_features(&w_gar, sr, 60, Some(gate as f64), ep_g);
        let (w_flat, ep_f) = renderer.synthesize_genome_ex(&g_flat, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_flat = compute_audio_features(&w_flat, sr, 60, Some(gate as f64), ep_f);

        assert!(
            f_gar.fast_vib_cents > f_slow.fast_vib_cents + 5.0,
            "12.5 Hz vib_cmp=2 must populate fast_vib_cents ({:.2} vs slow {:.2})",
            f_gar.fast_vib_cents, f_slow.fast_vib_cents
        );
        let l_slow_on_slow = compute_patch_loss(std::slice::from_ref(&f_slow), std::slice::from_ref(&f_slow), &g_slow, &[0.8], 0.0);
        let l_gar_on_slow = compute_patch_loss(&[f_slow], std::slice::from_ref(&f_gar), &g_gargle, &[0.8], 0.0);
        assert!(
            l_gar_on_slow > l_slow_on_slow + 0.15,
            "12.5 Hz gargle must score worse than musical slow vibrato (gar={l_gar_on_slow:.4} vs slow={l_slow_on_slow:.4})"
        );
        let l_gar_on_flat = compute_patch_loss(&[f_flat], &[f_gar], &g_gargle, &[0.8], 0.0);
        assert!(l_gar_on_flat > 0.25, "gargle against flat target should be strongly penalized ({l_gar_on_flat:.4})");
    }

    #[test]
    fn test_full_band_erb_burst_catches_lp_filtered_pop() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let lp_1c = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x1C,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let mut g_clean = SidGenome {
            ad: 0x5E,
            sr: 0xE8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_clean.wt_wave[0] = 0x41;

        let mut g_pop = g_clean;
        g_pop.wt_len = 6;
        g_pop.wt_wave[..6].copy_from_slice(&[0x41, 0x04, 0x21, 0x0F, 0x61, 0x41]);
        g_pop.wt_note[..6].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x00, 0x00]);

        let (w_c, ep_c) = renderer.synthesize_genome_ex(&g_clean, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&lp_1c), true, true);
        let f_c = compute_audio_features(&w_c, sr, 60, Some(gate as f64), ep_c);
        let (w_p, ep_p) = renderer.synthesize_genome_ex(&g_pop, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&lp_1c), true, true);
        let f_p = compute_audio_features(&w_p, sr, 60, Some(gate as f64), ep_p);

        assert!(
            f_p.max_interior_full_erb_burst > f_c.max_interior_full_erb_burst + 0.025,
            "full-band ERB burst should catch 0.4s waveform switch even under 0x1C LP filter ({:.4} vs {:.4})",
            f_p.max_interior_full_erb_burst, f_c.max_interior_full_erb_burst
        );
        let l_c = compute_patch_loss(std::slice::from_ref(&f_c), std::slice::from_ref(&f_c), &g_clean, &[0.8], 0.0);
        let l_p = compute_patch_loss(&[f_c], &[f_p], &g_pop, &[0.8], 0.0);
        assert!(l_p > l_c + 0.08, "LP-filtered pop must score cleanly worse (clean={l_c:.4} vs pop={l_p:.4})");
    }

    #[test]
    fn test_continuous_chroma_vec_rewards_in_key_and_bell_partials() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_c4 = SidGenome {
            ad: 0x2A,
            sr: 0xC8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_c4.wt_wave[0] = 0x21;

        let mut g_c5 = g_c4;
        g_c5.wt_note[0] = 0x0C;

        let (w_c4, ep4) = renderer.synthesize_genome_ex(&g_c4, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_c4 = compute_audio_features(&w_c4, sr, 60, Some(gate as f64), ep4);
        let (w_c5, ep5) = renderer.synthesize_genome_ex(&g_c5, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_c5 = compute_audio_features(&w_c5, sr, 60, Some(gate as f64), ep5);
        let (w_fs4, epf) = renderer.synthesize_genome_ex(&g_c4, crate::sid_model::SynthNoteParams::new(66, gate as f64, 0.8, 1), None, true, true);
        let f_fs4 = compute_audio_features(&w_fs4, sr, 60, Some(gate as f64), epf);

        let dot_oct: f32 = f_c4.chroma_vec.iter().zip(f_c5.chroma_vec.iter()).map(|(a, b)| a * b).sum();
        let dot_tritone: f32 = f_c4.chroma_vec.iter().zip(f_fs4.chroma_vec.iter()).map(|(a, b)| a * b).sum();
        assert!(dot_oct > 0.70, "C4 and C5 should share pitch-class chroma similarity ({dot_oct:.3})");
        assert!(dot_tritone < 0.25, "C4 and F#4 must have low chroma cosine similarity ({dot_tritone:.3})");
    }

    #[test]
    fn test_time_evolving_sust_erb_distinguishes_closing_lp() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_saw = SidGenome {
            ad: 0x0A,
            sr: 0xC8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_saw.wt_wave[0] = 0x21;

        let f_close = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x22,
            filt_res: 2,
            filt_voice_mask: 0x07,
            filt_env_start: 0xC8,
            filt_env_ticks: 14,
            filt_env_step: -10,
            ..FilterSpec::default()
        };
        let f_static = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x90,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let (w_cl, ep_cl) = renderer.synthesize_genome_ex(&g_saw, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&f_close), true, true);
        let f_cl = compute_audio_features(&w_cl, sr, 60, Some(gate as f64), ep_cl);
        let (w_st, ep_st) = renderer.synthesize_genome_ex(&g_saw, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&f_static), true, true);
        let f_st = compute_audio_features(&w_st, sr, 60, Some(gate as f64), ep_st);

        assert!(
            f_cl.sust_erb_early[18] > f_cl.sust_erb_late[18] + 0.05,
            "closing LP should darken late sustain ERB relative to early sustain ({:.3} vs {:.3})",
            f_cl.sust_erb_early[18], f_cl.sust_erb_late[18]
        );
        let l_close = compute_patch_loss(std::slice::from_ref(&f_cl), std::slice::from_ref(&f_cl), &g_saw, &[0.8], 0.0);
        let l_static = compute_patch_loss(&[f_cl], &[f_st], &g_saw, &[0.8], 0.0);
        assert!(l_static > l_close + 0.10, "time-evolving ERB must reject static open filter ({l_static:.4} vs {l_close:.4})");
    }

    #[test]
    fn test_early_flute_02_04s_click_rejected() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_clean = SidGenome {
            ad: 0x5E,
            sr: 0xE8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_clean.wt_wave[0] = 0x41;

        // Exact v7 Flute click pattern: 41 at tick 0 -> 21 at tick 1 (0.02s) -> 41 at tick 2 (0.04s)
        let mut g_click = g_clean;
        g_click.wt_len = 3;
        g_click.wt_wave[..3].copy_from_slice(&[0x41, 0x21, 0x41]);

        let (w_c, ep_c) = renderer.synthesize_genome_ex(&g_clean, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_c = compute_audio_features(&w_c, sr, 60, Some(gate as f64), ep_c);
        let (w_k, ep_k) = renderer.synthesize_genome_ex(&g_click, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_k = compute_audio_features(&w_k, sr, 60, Some(gate as f64), ep_k);

        assert!(
            f_k.max_interior_full_erb_burst > f_c.max_interior_full_erb_burst + 0.02
                || f_k.max_interior_sample_click > f_c.max_interior_sample_click + 0.3,
            "early 0.02..0.04s 41->21->41 click must be visible (full_erb={:.4} vs {:.4}, sclick={:.3} vs {:.3})",
            f_k.max_interior_full_erb_burst, f_c.max_interior_full_erb_burst,
            f_k.max_interior_sample_click, f_c.max_interior_sample_click
        );
        let l_c = compute_patch_loss(std::slice::from_ref(&f_c), std::slice::from_ref(&f_c), &g_clean, &[0.8], 0.0);
        let l_k = compute_patch_loss(&[f_c], &[f_k], &g_click, &[0.8], 0.0);
        assert!(l_k > l_c + 0.08, "clean flute onset must beat 0.02s click (clean={l_c:.4} vs click={l_k:.4})");
    }

    #[test]
    fn test_dc_thump_and_peak_sample_click_on_wave_switch() {
        let sr = 48000u32;
        let gate = 1.00f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let lp_1c = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x1C,
            filt_res: 7,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let mut g_smooth = SidGenome {
            ad: 0x8E,
            sr: 0xE8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_smooth.wt_wave[0] = 0x41;

        let mut g_switch = g_smooth;
        g_switch.wt_len = 7;
        g_switch.wt_wave[..7].copy_from_slice(&[0x51, 0x01, 0x21, 0x0C, 0x61, 0x41, 0x41]);
        g_switch.wt_note[..7].copy_from_slice(&[0x00, 0x80, 0x00, 0x80, 0x00, 0x00, 0x00]);

        let (w_s, ep_s) = renderer.synthesize_genome_ex(&g_smooth, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&lp_1c), true, true);
        let f_s = compute_audio_features(&w_s, sr, 60, Some(gate as f64), ep_s);
        let (w_w, ep_w) = renderer.synthesize_genome_ex(&g_switch, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), Some(&lp_1c), true, true);
        let f_w = compute_audio_features(&w_w, sr, 60, Some(gate as f64), ep_w);

        assert!(
            f_w.max_interior_dc_thump > f_s.max_interior_dc_thump + 0.005
                || f_w.max_interior_sample_click > f_s.max_interior_sample_click + 0.35
                || f_w.max_interior_spec_jump > f_s.max_interior_spec_jump + 0.05,
            "mid-note waveform switch under LP must trigger DC thump ({:.4} vs {:.4}), sample click ({:.3} vs {:.3}), or spec jump ({:.4} vs {:.4})",
            f_w.max_interior_dc_thump, f_s.max_interior_dc_thump,
            f_w.max_interior_sample_click, f_s.max_interior_sample_click,
            f_w.max_interior_spec_jump, f_s.max_interior_spec_jump
        );
        let l_s = compute_patch_loss(std::slice::from_ref(&f_s), std::slice::from_ref(&f_s), &g_smooth, &[0.8], 0.0);
        let l_w = compute_patch_loss(&[f_s], &[f_w], &g_switch, &[0.8], 0.0);
        assert!(l_w > l_s + 0.08, "smooth must decisively beat wave-switch thump (smooth={l_s:.4} vs switch={l_w:.4})");
    }

    #[test]
    fn test_short_low_noise_exploit_rejected_by_flatness_crest() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 36i32; // C2 = 65.41 Hz
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_tonal = SidGenome {
            ad: 0x06,
            sr: 0x44,
            pt_init: 0x0380,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_tonal.wt_wave[0] = 0x41;

        let mut g_noise_cheat = g_tonal;
        g_noise_cheat.wt_len = 3;
        // 00: Noise (0x81), 01: Delay 7 frames (~140 ms), 02: Pulse (0x41)
        g_noise_cheat.wt_wave[0] = 0x81;
        g_noise_cheat.wt_note[0] = 0x00;
        g_noise_cheat.wt_wave[1] = 0x07;
        g_noise_cheat.wt_note[1] = 0x80;
        g_noise_cheat.wt_wave[2] = 0x41;
        g_noise_cheat.wt_note[2] = 0x00;

        let (w_tonal, ep_tonal) = renderer.synthesize_genome_ex(&g_tonal, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_tonal = compute_audio_features(&w_tonal, sr, midi_pitch, Some(gate as f64), ep_tonal);
        let (w_cheat, ep_cheat) = renderer.synthesize_genome_ex(&g_noise_cheat, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_cheat = compute_audio_features(&w_cheat, sr, midi_pitch, Some(gate as f64), ep_cheat);

        let loss_tonal = compute_patch_loss(std::slice::from_ref(&f_tonal), std::slice::from_ref(&f_tonal), &g_tonal, &[0.8], 0.0);
        let loss_cheat = compute_patch_loss(std::slice::from_ref(&f_tonal), std::slice::from_ref(&f_cheat), &g_noise_cheat, &[0.8], 0.0);
        assert!(
            f_tonal.early_acf > f_cheat.early_acf + 0.50,
            "140ms white-noise cheat on C2 short note must collapse early_acf (tonal {:.3} vs cheat {:.3})",
            f_tonal.early_acf, f_cheat.early_acf
        );
        assert!(
            f_cheat.early_flatness > f_tonal.early_flatness && f_cheat.sust_flatness > f_tonal.sust_flatness,
            "140ms white-noise cheat on C2 short note must raise 50..10500Hz flatness (tonal {:.3}/{:.3} vs cheat {:.3}/{:.3})",
            f_tonal.early_flatness, f_tonal.sust_flatness, f_cheat.early_flatness, f_cheat.sust_flatness
        );
        assert!(
            f_tonal.sust_crest > f_cheat.sust_crest,
            "140ms white-noise cheat on C2 short note must reduce sust_crest (tonal {:.3} vs cheat {:.3})",
            f_tonal.sust_crest, f_cheat.sust_crest
        );
        assert!(
            loss_cheat > loss_tonal + 0.50,
            "noise exploit loss ({loss_cheat:.4}) must strongly exceed tonal self-loss ({loss_tonal:.4})"
        );
    }

    #[test]
    fn test_short_note_140ms_tri_to_pulse_burst_rejected() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 36i32; // C2
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_tri = SidGenome {
            ad: 0x05,
            sr: 0x85,
            gatetimer: 0x42, // hold full 180 ms gate
            pt_init: 0x0380,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_tri.wt_wave[0] = 0x11;

        let mut g_burst = g_tri;
        g_burst.wt_len = 3;
        // 00: Tri (0x11), 01: Delay 7 frames (~140 ms), 02: Pulse (0x41)
        g_burst.wt_wave[0] = 0x11;
        g_burst.wt_note[0] = 0x00;
        g_burst.wt_wave[1] = 0x07;
        g_burst.wt_note[1] = 0x80;
        g_burst.wt_wave[2] = 0x41;
        g_burst.wt_note[2] = 0x00;

        let (w_tri, ep_tri) = renderer.synthesize_genome_ex(&g_tri, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_tri = compute_audio_features(&w_tri, sr, midi_pitch, Some(gate as f64), ep_tri);
        let (w_burst, ep_burst) = renderer.synthesize_genome_ex(&g_burst, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_burst = compute_audio_features(&w_burst, sr, midi_pitch, Some(gate as f64), ep_burst);

        assert!(
            f_burst.max_interior_up_erb_jump > f_tri.max_interior_up_erb_jump + 0.15,
            "t=140ms Tri->Pulse burst on short note must trigger upward mid/high ERB jump ({:.3} vs smooth {:.3})",
            f_burst.max_interior_up_erb_jump, f_tri.max_interior_up_erb_jump
        );
        let loss_tri = compute_patch_loss(std::slice::from_ref(&f_tri), std::slice::from_ref(&f_tri), &g_tri, &[0.8], 0.0);
        let loss_burst = compute_patch_loss(&[f_tri], &[f_burst], &g_burst, &[0.8], 0.0);
        assert!(
            loss_burst > loss_tri + 0.50,
            "mid-note Tri->Pulse burst loss ({loss_burst:.4}) must strongly exceed smooth ({loss_tri:.4})"
        );
    }

    #[test]
    fn test_short_note_release_tail_wavetable_switch_rejected() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 43i32; // G2 (matches Harpsichord [low/short])
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_smooth = SidGenome {
            ad: 0x2e,
            sr: 0xd6, // audible release tail past 180ms gate
            gatetimer: 0x42,
            pt_init: 0x0318,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_smooth.wt_wave[0] = 0x61;

        let mut g_rel_kink = g_smooth;
        g_rel_kink.wt_len = 3;
        // 00: Pulse+Saw (0x61), 01: Delay 13 frames (~260 ms, mid-release!), 02: Saw+Tri (0x31)
        g_rel_kink.wt_wave[0] = 0x61;
        g_rel_kink.wt_note[0] = 0x00;
        g_rel_kink.wt_wave[1] = 0x0d;
        g_rel_kink.wt_note[1] = 0x80;
        g_rel_kink.wt_wave[2] = 0x31;
        g_rel_kink.wt_note[2] = 0x00;

        let (w_smooth, ep_smooth) = renderer.synthesize_genome_ex(&g_smooth, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_smooth = compute_audio_features(&w_smooth, sr, midi_pitch, Some(gate as f64), ep_smooth);
        let (w_kink, ep_kink) = renderer.synthesize_genome_ex(&g_rel_kink, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_kink = compute_audio_features(&w_kink, sr, midi_pitch, Some(gate as f64), ep_kink);

        let disc_kink = f_kink.max_interior_spec_jump
            + f_kink.max_interior_up_erb_jump
            + f_kink.max_interior_full_erb_burst
            + f_kink.max_interior_step
            + f_kink.max_interior_hf_burst;
        let disc_smooth = f_smooth.max_interior_spec_jump
            + f_smooth.max_interior_up_erb_jump
            + f_smooth.max_interior_full_erb_burst
            + f_smooth.max_interior_step
            + f_smooth.max_interior_hf_burst;
        assert!(
            disc_kink > disc_smooth + 0.15,
            "t=260ms release-tail 0x61->0x31 kink on short note must trigger discontinuity guard (kink={disc_kink:.3} vs smooth={disc_smooth:.3}, spec_jump={:.3}/{:.3}, step={:.3}/{:.3}, hf_burst={:.3}/{:.3})",
            f_kink.max_interior_spec_jump, f_smooth.max_interior_spec_jump,
            f_kink.max_interior_step, f_smooth.max_interior_step,
            f_kink.max_interior_hf_burst, f_smooth.max_interior_hf_burst
        );
        let loss_smooth = compute_patch_loss(std::slice::from_ref(&f_smooth), std::slice::from_ref(&f_smooth), &g_smooth, &[0.8], 0.0);
        let loss_kink = compute_patch_loss(&[f_smooth], &[f_kink], &g_rel_kink, &[0.8], 0.0);
        assert!(
            loss_kink > loss_smooth + 0.20,
            "release-tail kink loss ({loss_kink:.4}) must clearly exceed smooth ({loss_smooth:.4})"
        );
    }

    #[test]
    fn test_short_note_release_vibrato_wobble_rejected() {
        let sr = 48000u32;
        let gate = 0.18f32;
        let midi_pitch = 60i32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_steady = SidGenome {
            ad: 0x09,
            sr: 0x2A, // ringing percussive decay into release tail
            wt_len: 1,
            ..SidGenome::default()
        };
        g_steady.wt_wave[0] = 0x11;

        let mut g_wobble = g_steady;
        g_wobble.has_vib = 1;
        g_wobble.vibdelay = 10; // kicks in at t = 0.20s (release tail past gate_f = 9!)
        g_wobble.vib_cmp = 4;
        g_wobble.vib_shift = 4;

        let (w_steady, ep_s) = renderer.synthesize_genome_ex(&g_steady, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_steady = compute_audio_features(&w_steady, sr, midi_pitch, Some(gate as f64), ep_s);
        let (w_wobble, ep_w) = renderer.synthesize_genome_ex(&g_wobble, crate::sid_model::SynthNoteParams::new(midi_pitch, gate as f64, 0.8, 1), None, true, true);
        let f_wobble = compute_audio_features(&w_wobble, sr, midi_pitch, Some(gate as f64), ep_w);

        assert!(
            f_wobble.max_win_vib_cents > f_steady.max_win_vib_cents + 10.0,
            "short-note release-tail VIB(del=10) wobble must be detected (wobble={:.1}c vs steady={:.1}c)",
            f_wobble.max_win_vib_cents, f_steady.max_win_vib_cents
        );
        let loss_steady = compute_patch_loss(std::slice::from_ref(&f_steady), std::slice::from_ref(&f_steady), &g_steady, &[0.8], 0.0);
        let loss_wobble = compute_patch_loss(&[f_steady], &[f_wobble], &g_wobble, &[0.8], 0.0);
        assert!(
            loss_wobble > loss_steady + 0.50,
            "short-note release wobble loss ({loss_wobble:.4}) must strongly exceed steady ({loss_steady:.4})"
        );
    }

    #[test]
    fn test_ffi_render_sf2_probe_vel_compat_and_dynamics() {
        let sr = 22050u32;
        let progs = [0i32];
        let n = (0.35f32 * sr as f32).round() as usize;
        let mut buf_legacy = vec![0.0f32; n];
        let mut buf_vel96 = vec![0.0f32; n];
        let mut buf_vel32 = vec![0.0f32; n];
        let mut buf_vel127 = vec![0.0f32; n];

        let tmp_sf2 = crate::sf2_synth::TempSf2File::new("probe_vel");
        let sf2 = std::ffi::CString::new(tmp_sf2.as_str()).unwrap();
        let path_ptr = sf2.as_ptr();

        let w1 = unsafe {
            chipforge_render_sf2_probe(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, buf_legacy.as_mut_ptr(), n)
        };
        let w2 = unsafe {
            chipforge_render_sf2_probe_vel(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, buf_vel96.as_mut_ptr(), n)
        };
        assert_eq!(w1, n);
        assert_eq!(w2, n);
        assert_eq!(buf_legacy, buf_vel96, "chipforge_render_sf2_probe_vel(96) must match legacy probe bit-for-bit");

        let w3 = unsafe {
            chipforge_render_sf2_probe_vel(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 32, buf_vel32.as_mut_ptr(), n)
        };
        let w4 = unsafe {
            chipforge_render_sf2_probe_vel(path_ptr, progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 127, buf_vel127.as_mut_ptr(), n)
        };
        assert_eq!(w3, n);
        assert_eq!(w4, n);
        let rms = |xs: &[f32]| (xs.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / xs.len() as f64).sqrt();
        assert!(rms(&buf_vel127) > rms(&buf_vel32), "vel=127 RMS must exceed vel=32 RMS");

        // Also verify fallback probe (null sf2_path) respects velocity dynamics and vel=96 bit-identity
        let mut fb_legacy = vec![0.0f32; n];
        let mut fb_vel96 = vec![0.0f32; n];
        let mut fb_vel32 = vec![0.0f32; n];
        let mut fb_vel127 = vec![0.0f32; n];
        unsafe {
            assert_eq!(chipforge_render_sf2_probe(std::ptr::null(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, fb_legacy.as_mut_ptr(), n), n);
            assert_eq!(chipforge_render_sf2_probe_vel(std::ptr::null(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, fb_vel96.as_mut_ptr(), n), n);
            assert_eq!(chipforge_render_sf2_probe_vel(std::ptr::null(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 32, fb_vel32.as_mut_ptr(), n), n);
            assert_eq!(chipforge_render_sf2_probe_vel(std::ptr::null(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 127, fb_vel127.as_mut_ptr(), n), n);
        }
        assert_eq!(fb_legacy, fb_vel96, "fallback probe vel=96 must match legacy probe bit-for-bit");
        assert!(rms(&fb_vel127) > rms(&fb_vel32), "fallback vel=127 RMS must exceed vel=32 RMS");
    }

    #[test]
    fn test_ffi_render_sf2_probe_raw_validation_and_scaling() {
        let sr = 22050u32;
        let progs = [0i32];
        let n = (0.35f32 * sr as f32).round() as usize;
        let mut buf = vec![0.0f32; n];

        let empty_c = std::ffi::CString::new("   ").unwrap();
        let missing_c = std::ffi::CString::new(r"Z:\nonexistent_chipforge_probe_test_12345.sf2").unwrap();

        // 1. Invalid paths and pointers must return 0 for both length-query and render calls.
        unsafe {
            assert_eq!(chipforge_render_sf2_probe_raw(std::ptr::null(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, 100, 127, std::ptr::null_mut(), 0), 0);
            assert_eq!(chipforge_render_sf2_probe_raw(std::ptr::null(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, 100, 127, buf.as_mut_ptr(), n), 0);
            assert_eq!(chipforge_render_sf2_probe_raw(empty_c.as_ptr(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, 100, 127, std::ptr::null_mut(), 0), 0);
            assert_eq!(chipforge_render_sf2_probe_raw(missing_c.as_ptr(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, 100, 127, std::ptr::null_mut(), 0), 0);
            assert_eq!(chipforge_render_sf2_probe_raw(missing_c.as_ptr(), progs.as_ptr(), progs.len(), 60, 0.20, 0.35, sr, 0, 96, 100, 127, buf.as_mut_ptr(), n), 0);
        }

        // 2. Write a deterministic minimal SF2 to a temp file so this test NEVER skips on any host.
        let tmp_sf2 = crate::sf2_synth::TempSf2File::new("raw_probe");
        let tmp_c = std::ffi::CString::new(tmp_sf2.as_str()).unwrap();

        // Null `progs` with `num_progs > 0` must be rejected with 0 instead of defaulting to GM 0.
        unsafe {
            assert_eq!(chipforge_render_sf2_probe_raw(tmp_c.as_ptr(), std::ptr::null(), 1, 60, 0.20, 0.35, sr, 0, 96, 100, 127, std::ptr::null_mut(), 0), 0);
            assert_eq!(chipforge_render_sf2_probe_raw(tmp_c.as_ptr(), std::ptr::null(), 1, 60, 0.20, 0.35, sr, 0, 96, 100, 127, buf.as_mut_ptr(), n), 0);
        }

        // Length query on a valid SF2 returns exact sample count `n`.
        let queried = unsafe {
            chipforge_render_sf2_probe_raw(tmp_c.as_ptr(), progs.as_ptr(), progs.len(), 69, 0.20, 0.35, sr, 0, 100, 100, 127, std::ptr::null_mut(), 0)
        };
        assert_eq!(queried, n, "length query must return expected sample count");

        let mut raw_cc100 = vec![0.0f32; n];
        let mut raw_cc30 = vec![0.0f32; n];
        let mut raw_cc11_32 = vec![0.0f32; n];
        let mut norm_vel = vec![0.0f32; n];
        unsafe {
            assert_eq!(chipforge_render_sf2_probe_raw(tmp_c.as_ptr(), progs.as_ptr(), progs.len(), 69, 0.20, 0.35, sr, 0, 100, 100, 127, raw_cc100.as_mut_ptr(), n), n);
            assert_eq!(chipforge_render_sf2_probe_raw(tmp_c.as_ptr(), progs.as_ptr(), progs.len(), 69, 0.20, 0.35, sr, 0, 100, 30, 127, raw_cc30.as_mut_ptr(), n), n);
            assert_eq!(chipforge_render_sf2_probe_raw(tmp_c.as_ptr(), progs.as_ptr(), progs.len(), 69, 0.20, 0.35, sr, 0, 100, 100, 32, raw_cc11_32.as_mut_ptr(), n), n);
            assert_eq!(chipforge_render_sf2_probe_vel(tmp_c.as_ptr(), progs.as_ptr(), progs.len(), 69, 0.20, 0.35, sr, 0, 100, norm_vel.as_mut_ptr(), n), n);
        }

        let rms = |xs: &[f32]| (xs.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / xs.len() as f64).sqrt();
        let peak = |xs: &[f32]| xs.iter().fold(0.0f32, |acc, &x| acc.max(x.abs()));

        assert!(rms(&raw_cc100) > 1e-4, "minimal SF2 raw probe must produce non-silent audio");
        assert!(rms(&raw_cc100) > rms(&raw_cc30) * 1.5, "raw SF2 CC7=100 must exceed CC7=30");
        assert!(rms(&raw_cc100) > rms(&raw_cc11_32) * 1.5, "raw SF2 CC11=127 must exceed CC11=32");
        assert!(peak(&norm_vel) > 0.80, "normalized probe must peak near 0.85 (got {})", peak(&norm_vel));
        assert!(peak(&raw_cc30) < peak(&norm_vel) * 0.5, "unnormalized raw probe must preserve true quiet gain without 0.85 peak normalization");
    }

    #[test]
    fn test_sid_model_continuous_sustain_scaling_parity() {
        let renderer = FastGt2SidRenderer::new(22050, false, 1);
        let mut g = SidGenome {
            ad: 0x04,
            sr: 0x86, // base_s = 8
            wt_len: 1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x21;
        g.wt_note[0] = 0x00;

        // Monotonicity & continuity across the former 0.35 boundary:
        let mut prev_s = 0u8;
        for step in 1..=20 {
            let dyn_v = step as f64 * 0.05;
            let seq = renderer.build_voice_frames_ex(&g, 60, 0.25, dyn_v, 1, true, None, None, 0.0);
            let s_nibble = (seq.frame_sr[2] >> 4) & 0x0F;
            assert!(s_nibble >= prev_s, "sustain nibble must be monotonic with velocity_dyn (step={step}, prev={prev_s}, cur={s_nibble})");
            prev_s = s_nibble;
        }
        let s_349 = (renderer.build_voice_frames_ex(&g, 60, 0.25, 0.349, 1, true, None, None, 0.0).frame_sr[2] >> 4) & 0x0F;
        let s_350 = (renderer.build_voice_frames_ex(&g, 60, 0.25, 0.350, 1, true, None, None, 0.0).frame_sr[2] >> 4) & 0x0F;
        assert_eq!(s_349, s_350, "no discontinuous sustain jump at velocity_dyn=0.35 (349={s_349}, 350={s_350})");

        // Exact parity between build_voice_frames_ex and synthesize_channel_sequence_dry at low velocity (<0.35):
        let single_wav = renderer.synthesize_genome(&g, crate::sid_model::SynthNoteParams::new(60, 0.30, 0.25, 1), None, true).0;
        let seq_wav = renderer.synthesize_channel_sequence_dry(
            &[(0.0, 0.30, &g, 60, 0.25)],
            single_wav.len() as f64 / 22050.0,
        );
        let rms = |xs: &[f32]| (xs.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / xs.len() as f64).sqrt();
        let tail_start = (22050 * 15 / 100).min(single_wav.len().min(seq_wav.len()));
        let tail_end = (22050 * 28 / 100).min(single_wav.len().min(seq_wav.len()));
        let r1 = rms(&single_wav[tail_start..tail_end]);
        let r2 = rms(&seq_wav[tail_start..tail_end]);
        assert!((r1 - r2).abs() < 0.02, "single-note and channel-sequence sustain must match at low dyn (r1={r1:.4}, r2={r2:.4})");
    }

    #[test]
    fn test_ffi_synth_genome_raw_preserves_resonant_peak_above_one() {
        let mut g = SidGenome {
            ad: 0x44,
            sr: 0xF4,
            firstwave: 0xFF,
            gatetimer: 0x81,
            pt_init: 0x0800,
            wt_len: 1,
            wt_loop: -1,
            ..SidGenome::default()
        };
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0x00;

        let f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xB0, // LP+BP
            filt_cutoff: 0x04,
            filt_res: 15, // high Q resonant boost on bass harmonics
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let mut env_norm = 0.0f32;
        let mut env_raw = 0.0f32;
        let req = unsafe {
            chipforge_synth_genome_raw(&g, &f, 43, 0.45, 1.0, 1, 22050, 0, 4, 1, std::ptr::null_mut(), 0, &mut env_raw)
        };
        assert!(req > 2000, "length query must return valid sample count, got {req}");

        let mut buf_norm = vec![0.0f32; req];
        let mut buf_raw = vec![0.0f32; req];
        unsafe {
            assert_eq!(chipforge_synth_genome(&g, &f, 43, 0.45, 1.0, 1, 22050, 0, 4, 1, buf_norm.as_mut_ptr(), req, &mut env_norm), req);
            assert_eq!(chipforge_synth_genome_raw(&g, &f, 43, 0.45, 1.0, 1, 22050, 0, 4, 1, buf_raw.as_mut_ptr(), req, &mut env_raw), req);
        }

        let peak_norm = buf_norm.iter().fold(0.0f32, |a, &x| a.max(x.abs()));
        let peak_raw = buf_raw.iter().fold(0.0f32, |a, &x| a.max(x.abs()));
        assert!(peak_norm <= 1.0001, "normalized synth_genome must clamp peak <= 1.0, got {peak_norm}");
        assert!(peak_raw > 1.05, "raw synth_genome must preserve unnormalized resonant peak > 1.05, got {peak_raw}");
        assert!(peak_raw > peak_norm * 1.05, "raw resonant peak ({peak_raw}) must exceed peak-normalized ({peak_norm})");
    }

    #[test]
    fn test_render_sf2_combo_probe_ffi() {
        let sr = 22050u32;
        let layers = [
            sf2_synth::Sf2MixLayer { bank: 0, prog: 0, gain: 1.0, transpose: 0 },
            sf2_synth::Sf2MixLayer { bank: 0, prog: 48, gain: 0.7, transpose: 12 },
        ];
        // 1. Length query when out_buf is null or out_len == 0
        let req_len = unsafe {
            chipforge_render_sf2_combo_probe(
                std::ptr::null(),
                layers.as_ptr(),
                layers.len(),
                60,
                0.20,
                0.35,
                sr,
                96,
                std::ptr::null_mut(),
                0,
            )
        };
        let expected_len = (0.35f32 * sr as f32).round() as usize;
        assert_eq!(req_len, expected_len);

        // 2. Fallback audio when sf2_path is null
        let mut buf = vec![0.0f32; req_len];
        let written = unsafe {
            chipforge_render_sf2_combo_probe(
                std::ptr::null(),
                layers.as_ptr(),
                layers.len(),
                60,
                0.20,
                0.35,
                sr,
                96,
                buf.as_mut_ptr(),
                buf.len(),
            )
        };
        assert_eq!(written, req_len);
        assert!(buf.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
        let rms = (buf.iter().map(|&x| (x as f64) * (x as f64)).sum::<f64>() / buf.len() as f64).sqrt();
        assert!(rms > 0.01, "combo fallback probe should produce audible audio, got rms={rms}");
    }

    #[test]
    fn test_sync_ringmod_0x17_keeps_pitch_locked() {
        let sr = 48000u32;
        let gate = 0.80f32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_17 = SidGenome {
            ad: 0x0A,
            sr: 0x8A,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_17.wt_wave[0] = 0x17;
        g_17.ring_mod_ratio = 2.609;

        let (w_17, ep_17) = renderer.synthesize_genome_ex(&g_17, crate::sid_model::SynthNoteParams::new(60, gate as f64, 0.8, 1), None, true, true);
        let f_17 = compute_audio_features(&w_17, sr, 60, Some(gate as f64), ep_17);
        let c0_c7_energy = f_17.chroma_vec[0] * f_17.chroma_vec[0] + f_17.chroma_vec[7] * f_17.chroma_vec[7];
        assert!(
            c0_c7_energy > 0.35,
            "0x17 Sync+Ringmod bell must remain pitch-anchored in key (chroma[0]={:.3}, chroma[7]={:.3})",
            f_17.chroma_vec[0], f_17.chroma_vec[7]
        );
    }

    #[test]
    fn test_ffi_refine_and_render_cross_sid_variants() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let sr = 22050u32;
        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.30,
            velocity_dyn: 0.8,
        };
        let mut ref_g1 = SidGenome {
            ad: 0x08,
            sr: 0xA8,
            wt_len: 1,
            ..SidGenome::default()
        };
        ref_g1.wt_wave[0] = 0x21;

        let mut ref_g2 = SidGenome {
            ad: 0x04,
            sr: 0x16,
            wt_len: 1,
            ..SidGenome::default()
        };
        ref_g2.wt_wave[0] = 0x41;
        ref_g2.wt_note[0] = 0x0C;
        let ref_f2 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xA0,
            filt_cutoff: 0x80,
            filt_res: 5,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let genomes_in = [ref_g1, ref_g2];
        let filters_in = [FilterSpec::default(), ref_f2];
        let detunes_in = [0.0f32, 6.0f32];
        let vols_in = [15u8, 6u8];
        let req_len = unsafe {
            chipforge_render_cross_sid_note_exact(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                0.0,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                std::ptr::null_mut(),
                0,
            )
        };
        assert!(req_len > 0);
        let mut ref_wav = vec![0.0f32; req_len];
        let written = unsafe {
            chipforge_render_cross_sid_note_exact(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                0.0,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                ref_wav.as_mut_ptr(),
                ref_wav.len(),
            )
        };
        assert_eq!(written, req_len);

        let stereo_len = unsafe {
            chipforge_render_cross_sid_note_stereo(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                std::ptr::null_mut(),
                0,
            )
        };
        assert_eq!(stereo_len, req_len * 2);
        let mut stereo_wav = vec![0.0f32; stereo_len];
        let stereo_written = unsafe {
            chipforge_render_cross_sid_note_stereo(
                genomes_in.as_ptr(),
                filters_in.as_ptr(),
                detunes_in.as_ptr(),
                vols_in.as_ptr(),
                2,
                sample.midi_pitch,
                sample.gate_sec,
                sample.velocity_dyn,
                sr,
                0,
                1,
                0,
                stereo_wav.as_mut_ptr(),
                stereo_wav.len(),
            )
        };
        assert_eq!(stereo_written, stereo_len);
        let lr_diff: f32 = stereo_wav
            .as_chunks::<2>()
            .0
            .iter()
            .map(|&[l, r]| (l - r).abs())
            .sum();
        assert!(lr_diff > 1e-2, "Stereo Cross-SID output must have L/R width");

        let wav_ptrs = [ref_wav.as_ptr()];
        let wav_lens = [ref_wav.len()];
        let opts = SearchOptions {
            max_inner_threads: 1,
            ..SearchOptions::default()
        };
        let mut out_res = CrossSidVariantsResult::default();
        let rc = unsafe {
            chipforge_refine_cross_sid_variants_with_buckets_ex(
                &ref_g1,
                std::ptr::null(),
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                &sample,
                1,
                sr,
                0,
                1,
                0.0,
                &opts,
                std::ptr::null(),
                std::ptr::null(),
                0,
                std::ptr::null(),
                0,
                &mut out_res,
            )
        };
        assert_eq!(rc, 0);
        assert!(out_res.cross_2v_loss.is_finite());
        assert!(out_res.cross_3v_loss.is_finite());
        let cuda_flag = chipforge_cuda_available();
        assert!(matches!(cuda_flag, 0 | 1), "unexpected chipforge_cuda_available() value: {cuda_flag}");
    }

    #[test]
    fn test_stateful_sidfont_sequence_stereo_stealing_chord_and_multichip() {
        let sr = 48000u32;

        // 1-SID sustained pulse genome + filter
        let mut g_solo = SidGenome {
            ad: 0x00,
            sr: 0xF8, // full sustain, medium release
            gatetimer: 0x02,
            firstwave: 0xFF,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_solo.wt_wave[0] = 0x41;
        g_solo.pt_init = 0x0480;

        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x48,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..FilterSpec::default()
        };

        let tier_1v = [SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            target_chip: 0,
            is_same_chip: 1,
            _pad: 0,
        }];

        // (a) Channel 0 voice stealing / hard-restart cut-off test:
        // Compare sustained C3 (0..1.1s) vs C3 (0..1.1s) stolen at t=0.20s by short E5 (0.20..0.38s) on channel=0.
        let solo_note = [SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 1.05,
            midi_pitch: 48,
            velocity_dyn: 0.9,
            channel: 0,
            tier_index: 0,
        }];
        let stolen_notes = [
            SidSequenceNote {
                start_sec: 0.0,
                gate_sec: 1.05,
                midi_pitch: 48,
                velocity_dyn: 0.9,
                channel: 0,
                tier_index: 0,
            },
            SidSequenceNote {
                start_sec: 0.20,
                gate_sec: 0.18,
                midi_pitch: 76,
                velocity_dyn: 0.9,
                channel: 0,
                tier_index: 0,
            },
        ];
        let mut g_fast_rel = g_solo;
        g_fast_rel.sr = 0xF2; // fast release (~48ms) so note 2 ends well before 0.80s
        let req_frames = unsafe {
            chipforge_render_sidfont_sequence_stereo(
                tier_1v.as_ptr(),
                1,
                &g_fast_rel,
                &f_lp,
                &0.0,
                &15,
                1,
                stolen_notes.as_ptr(),
                stolen_notes.len(),
                1.10,
                0,
                1,
                1,
                sr,
                std::ptr::null_mut(),
                0,
            )
        };
        assert_eq!(req_frames, (1.10 * sr as f64).round() as usize);

        let mut buf_solo = vec![0.0f32; req_frames * 2];
        let mut buf_stolen = vec![0.0f32; req_frames * 2];
        unsafe {
            let w0 = chipforge_render_sidfont_sequence_stereo(
                tier_1v.as_ptr(), 1, &g_fast_rel, &f_lp, &0.0, &15, 1,
                solo_note.as_ptr(), 1, 1.10, 0, 1, 1, sr, buf_solo.as_mut_ptr(), req_frames,
            );
            let w1 = chipforge_render_sidfont_sequence_stereo(
                tier_1v.as_ptr(), 1, &g_fast_rel, &f_lp, &0.0, &15, 1,
                stolen_notes.as_ptr(), 2, 1.10, 0, 1, 1, sr, buf_stolen.as_mut_ptr(), req_frames,
            );
            assert_eq!(w0, req_frames);
            assert_eq!(w1, req_frames);
        }
        assert!(buf_stolen.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
        let rms_window = |buf: &[f32], t0: f64, t1: f64| -> f32 {
            let i0 = (t0 * sr as f64).round() as usize;
            let i1 = ((t1 * sr as f64).round() as usize).min(buf.len() / 2);
            let sq: f64 = (i0..i1).map(|i| (buf[i * 2] as f64).powi(2)).sum();
            (sq / (i1 - i0).max(1) as f64).sqrt() as f32
        };
        let solo_late = rms_window(&buf_solo, 0.80, 1.00);
        let stolen_late = rms_window(&buf_stolen, 0.80, 1.00);
        assert!(
            solo_late > 0.05 && stolen_late < 0.015,
            "Channel-0 steal must cut off Note 1 (solo_late={solo_late:.4}, stolen_late={stolen_late:.4})"
        );

        // (b) 3-note chord with channel = -1 plays simultaneously on voices 0/1/2
        let chord_notes = [
            SidSequenceNote { start_sec: 0.0, gate_sec: 0.45, midi_pitch: 60, velocity_dyn: 0.9, channel: -1, tier_index: 0 },
            SidSequenceNote { start_sec: 0.0, gate_sec: 0.45, midi_pitch: 64, velocity_dyn: 0.9, channel: -1, tier_index: 0 },
            SidSequenceNote { start_sec: 0.0, gate_sec: 0.45, midi_pitch: 67, velocity_dyn: 0.9, channel: -1, tier_index: 0 },
        ];
        let mut g_tri = g_solo;
        g_tri.sr = 0xF5;
        g_tri.wt_wave[0] = 0x11; // pure Triangle for razor-sharp fundamental peaks
        let layers_tri = [SequenceLayerSpec {
            genome: g_tri,
            filter: FilterSpec::default(),
            detune_cents: 0.0,
            vol: 15,
        }];
        let chord_wav = render_sidfont_sequence_stereo(
            &tier_1v,
            &layers_tri,
            &chord_notes,
            crate::sid_model::SidSequenceRenderConfig {
                total_sec: 0.50,
                is_6581: false,
                multispeed: 1,
                aa_decimation: true,
                sample_rate: sr,
            },
        );
        let mono: Vec<f32> = chord_wav.as_chunks::<2>().0.iter().map(|&[l, _]| l).collect();
        let goertzel_mag = |freq_hz: f64| -> f32 {
            let s0 = (0.08 * sr as f64) as usize;
            let len = (0.30 * sr as f64) as usize;
            let w = 2.0 * std::f64::consts::PI * freq_hz / sr as f64;
            let (mut re, mut im) = (0.0f64, 0.0f64);
            for (k, &x) in mono[s0..s0 + len].iter().enumerate() {
                re += (x as f64) * (w * k as f64).cos();
                im -= (x as f64) * (w * k as f64).sin();
            }
            ((re * re + im * im).sqrt() / len as f64) as f32
        };
        let mag_c4 = goertzel_mag(261.6256);
        let mag_e4 = goertzel_mag(329.6276);
        let mag_g4 = goertzel_mag(391.9954);
        let min_triad = mag_c4.min(mag_e4).min(mag_g4);
        let max_triad = mag_c4.max(mag_e4).max(mag_g4);
        assert!(
            min_triad > 0.01 && min_triad > 0.30 * max_triad,
            "3-note LRU chord must sound all 3 voices simultaneously (C4={mag_c4:.4}, E4={mag_e4:.4}, G4={mag_g4:.4})"
        );

        // (c) 2-SID & 3-SID stateful stereo output is non-silent, finite, and wide
        for n_chips in [2usize, 3usize] {
            let tier_cs = [SidSequenceTier {
                layer_offset: 0,
                layer_count: n_chips as u32,
                voices_per_chip: 1,
                target_chip: 0,
                is_same_chip: 0,
                _pad: 0,
            }];
            let mut lspecs = Vec::with_capacity(n_chips);
            for k in 0..n_chips {
                lspecs.push(SequenceLayerSpec {
                    genome: g_solo,
                    filter: f_lp,
                    detune_cents: (k as f32) * 7.0 - 4.0,
                    vol: 15,
                });
            }
            let seq_wav = render_sidfont_sequence_stereo(
                &tier_cs,
                &lspecs,
                &chord_notes[..2],
                crate::sid_model::SidSequenceRenderConfig {
                    total_sec: 0.55,
                    is_6581: false,
                    multispeed: 1,
                    aa_decimation: true,
                    sample_rate: sr,
                },
            );
            assert!(seq_wav.iter().all(|v| v.is_finite() && v.abs() <= 1.0001));
            let rms_l = (seq_wav.as_chunks::<2>().0.iter().map(|&[l, _]| l * l).sum::<f32>()
                / (seq_wav.len() / 2) as f32)
                .sqrt();
            let diff_lr: f32 = seq_wav.as_chunks::<2>().0.iter().map(|&[l, r]| (l - r).abs()).sum();
            assert!(rms_l > 0.02, "{n_chips}-SID sequence must be non-silent (rms={rms_l:.4})");
            assert!(diff_lr > 1.0, "{n_chips}-SID sequence must have stereo spread (diff_lr={diff_lr:.3})");
        }

        // (d) Same-Chip 2V/3V multi-layer tiers route all layers onto target_chip voices V1..V2/V3 (never spread across SIDs)
        for vp in [2u8, 3u8] {
            let tier_sc = [SidSequenceTier {
                layer_offset: 0,
                layer_count: vp as u32,
                voices_per_chip: vp,
                target_chip: 2,
                is_same_chip: 1,
                _pad: 0,
            }];
            let mut lspecs = Vec::with_capacity(vp as usize);
            for k in 0..vp as usize {
                lspecs.push(SequenceLayerSpec {
                    genome: g_solo,
                    filter: f_lp,
                    detune_cents: (k as f32) * 5.0,
                    vol: 15,
                });
            }
            let (wav, vbufs) = crate::sid_model::render_sidfont_sequence_stereo_with_voices(
                &tier_sc,
                &lspecs,
                &solo_note,
                crate::sid_model::SidSequenceRenderConfig {
                    total_sec: 0.55,
                    is_6581: false,
                    multispeed: 1,
                    aa_decimation: true,
                    sample_rate: sr,
                },
            );
            assert_eq!(vbufs.len(), 9, "target_chip=2 must allocate 3-SID voice buffers");
            let max_abs = |buf: &[i16]| buf.iter().map(|&x| x.unsigned_abs()).max().unwrap_or(0);
            for (v, vbuf) in vbufs.iter().enumerate().take(6) {
                assert_eq!(max_abs(vbuf), 0, "Same-Chip {vp}V on Center SID must leave SID1/SID2 voice {v} silent");
            }
            for v in 0..(vp as usize) {
                assert!(max_abs(&vbufs[6 + v]) > 100, "Same-Chip {vp}V on Center SID must produce audio on SID3 V{}", v + 1);
            }
            if vp == 2 {
                assert_eq!(max_abs(&vbufs[8]), 0, "Same-Chip 2V must leave SID3 V3 silent");
            }
            let diff_lr: f32 = wav.as_chunks::<2>().0.iter().map(|&[l, r]| (l - r).abs()).sum();
            assert!(diff_lr < 1e-3, "Same-Chip {vp}V on Center SID must be mono-centered (diff_lr={diff_lr})");
        }
    }

    #[test]
    fn test_drum_chatter_and_sanitize_safety() {
        use crate::drums::{compute_drum_audio_features, sanitize_drum_genome};

        let mut g_cmd = SidGenome {
            wt_len: 5,
            ..SidGenome::default()
        };
        g_cmd.wt_wave[0] = 0x81;
        g_cmd.wt_note[0] = 0xBC;
        g_cmd.wt_wave[1] = 0x15;
        g_cmd.wt_note[1] = 0x9E;
        g_cmd.wt_wave[2] = 0xF2;
        g_cmd.wt_note[2] = 0x54;
        g_cmd.wt_wave[3] = 0x04;
        g_cmd.wt_note[3] = 0x80;
        g_cmd.wt_wave[4] = 0xF6;
        g_cmd.wt_note[4] = 0x08;
        sanitize_drum_genome(&mut g_cmd, 36, 1);
        assert_eq!(g_cmd.wt_wave[1], 0x15, "RingMod bit must be preserved");
        assert_eq!(g_cmd.wt_wave[2], 0xF2, "0xF2 porta-down cmd must be preserved");
        assert_eq!(g_cmd.wt_note[2], 0x54, "0xF2 speed byte must not be clamped as note");
        assert_eq!(g_cmd.wt_wave[4], 0xF6, "0xF6 SETSR cmd must not be stripped by !0x04");
        assert_eq!(g_cmd.wt_note[4], 0x08, "0xF6 SR byte must be preserved");

        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_smooth = SidGenome {
            ad: 0x0A,
            sr: 0x4A,
            firstwave: 0x09,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_smooth.wt_wave[0] = 0x81;
        g_smooth.wt_note[0] = 0xDC;

        let mut g_chatter = g_smooth;
        g_chatter.wt_len = 2;
        g_chatter.wt_loop = 0;
        g_chatter.wt_wave[0] = 0x21;
        g_chatter.wt_note[0] = 0xDA;
        g_chatter.wt_wave[1] = 0x81;
        g_chatter.wt_note[1] = 0xDC;

        let (w_smooth, _) = renderer.synthesize_genome_with_len_ex(
            &g_smooth, 46, 0.50, 1.0, 1, None, true, true, Some(0.90),
        );
        let (w_chatter, _) = renderer.synthesize_genome_with_len_ex(
            &g_chatter, 46, 0.50, 1.0, 1, None, true, true, Some(0.90),
        );
        let f_smooth = compute_drum_audio_features(&w_smooth, sr);
        let f_chatter = compute_drum_audio_features(&w_chatter, sr);
        assert!(
            f_chatter.am_chatter > f_smooth.am_chatter + 0.08,
            "Saw<->Noise loop should have much higher am_chatter ({} vs {})",
            f_chatter.am_chatter,
            f_smooth.am_chatter
        );
        assert!(
            f_chatter.hf_band_chatter > f_smooth.hf_band_chatter + 0.15,
            "Saw<->Noise loop should have much higher hf_band_chatter ({} vs {})",
            f_chatter.hf_band_chatter,
            f_smooth.hf_band_chatter
        );
    }

    #[test]
    fn test_chipforge_optimize_drum_ex_hp_filter_and_tail() {
        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome {
            role_ch: 2,
            ad: 0x0A,
            sr: 0x5A,
            gatetimer: 0x02,
            firstwave: 0x09,
            wt_len: 1,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x81;
        target_g.wt_note[0] = 0xDF;

        let target_f = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x64,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let (ref_wav, _) = renderer.synthesize_genome_with_len_ex(
            &target_g,
            46,
            0.60,
            1.0,
            1,
            Some(&target_f),
            true,
            true,
            Some(1.20),
        );
        assert!(
            ref_wav.len() >= (1.18 * sr as f64) as usize,
            "min_total_sec should prevent truncation at gate + 0.45s"
        );

        let sample = NoteSample {
            midi_pitch: 46,
            gate_sec: 0.60,
            velocity_dyn: 1.0,
        };
        let mut bad_seed = SidGenome {
            ad: 0x02,
            sr: 0x02,
            wt_len: 1,
            ..SidGenome::default()
        };
        bad_seed.wt_wave[0] = 0x11;
        bad_seed.wt_note[0] = 0x8C;

        let mut out_best = SidGenome::default();
        let mut out_filter = FilterSpec::default();
        let mut init_loss = 0.0f32;
        let mut best_loss = 0.0f32;
        let rc = unsafe {
            chipforge_optimize_drum_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &bad_seed,
                40,
                999,
                sr,
                0,
                1,
                1,
                &mut out_best,
                &mut out_filter,
                &mut init_loss,
                &mut best_loss,
            )
        };
        assert_eq!(rc, 0);
        assert!(
            best_loss < init_loss * 0.5,
            "drum_ex should strongly reduce loss (init={init_loss}, best={best_loss})"
        );
        assert_eq!(out_filter.filt_enabled, 1, "HP target should select an enabled filter");
    }

    #[test]
    fn test_chipforge_optimize_drum_2sid_and_rescue() {
        assert_eq!(std::mem::size_of::<Drum2SidResult>(), 336);

        let sr = 48000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Two-layer percussion target: sustained/decaying low-mid body + highpass crisp noise sizzle
        let mut g_body = SidGenome {
            role_ch: 2,
            ad: 0x09,
            sr: 0x58,
            firstwave: 0x09,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_body.wt_wave[0] = 0x11;
        g_body.wt_note[0] = 0xAA;

        let mut g_noise = SidGenome {
            role_ch: 2,
            ad: 0x06,
            sr: 0x05,
            firstwave: 0x09,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xDF;
        let f_noise = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x70,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let (y1, _) = renderer.synthesize_genome_with_len_ex(
            &g_body, 38, 0.25, 1.0, 1, None, true, true, Some(0.50),
        );
        let (y2, _) = renderer.synthesize_genome_with_len_ex(
            &g_noise, 38, 0.25, 1.0, 1, Some(&f_noise), true, true, Some(0.50),
        );
        let n = y1.len().min(y2.len());
        let ref_wav: Vec<f32> = (0..n).map(|i| (15.0 * y1[i] + 10.0 * y2[i]) / 25.0).collect();

        let sample = NoteSample {
            midi_pitch: 38,
            gate_sec: 0.25,
            velocity_dyn: 1.0,
        };
        let seed = SidGenome::default();
        let mut res = Drum2SidResult::default();
        let rc = unsafe {
            chipforge_optimize_drum_2sid_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed,
                60,
                4242,
                sr,
                0,
                1,
                &mut res,
            )
        };
        assert_eq!(rc, 0);
        assert!(res.loss_1v.is_finite());
        assert!(res.loss_2sid.is_finite());
        assert_eq!(res.has_2sid, 1, "2-layer body+HP-noise target should trigger has_2sid=1");
        assert!((1..=15).contains(&res.vol2));
        assert!(
            res.loss_2sid <= res.loss_1v - 0.12,
            "2-SID loss {} should beat 1v loss {} by >= 0.12",
            res.loss_2sid,
            res.loss_1v
        );
    }

    #[test]
    fn test_cross_3v_lowpass_noise_rumble_penalty() {
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Clean tonal mid/short piano-like reference (Saw + Triangle across C4..B4)
        let g_tonal = SidGenome {
            ad: 0x09,
            sr: 0x76,
            firstwave: 0x21,
            wt_len: 2,
            wt_wave: [0x21, 0x11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            ..SidGenome::default()
        };
        let mut g_tri = SidGenome {
            ad: 0x0A,
            sr: 0x86,
            firstwave: 0x11,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_tri.wt_wave[0] = 0x11;

        // Layer 3: quiet continuous LP $10 white noise hiss/rumble (vol=4/15, sustain 86% = 0xD)
        let mut g_noise = SidGenome {
            ad: 0x08,
            sr: 0xD8,
            firstwave: 0x81,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_noise.wt_wave[0] = 0x81;
        let f_lp10 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x10,
            filt_res: 0,
            filt_voice_mask: 0x01,
            ..Default::default()
        };

        let samples = vec![
            NoteSample { midi_pitch: 60, gate_sec: 0.18, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 67, gate_sec: 0.18, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 71, gate_sec: 0.18, velocity_dyn: 0.85 },
        ];
        let mut ref_feats = Vec::new();
        let mut clean_feats = Vec::new();
        let mut dirty_feats = Vec::new();

        for s in &samples {
            let (w1, ep1) = renderer.synthesize_genome_ex(&g_tonal, crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, 1.0, 1), None, false, true);
            let (w2, ep2) = renderer.synthesize_genome_ex(&g_tri, crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, 1.0, 1), None, false, true);
            let (wn, _) = renderer.synthesize_genome_ex(&g_noise, crate::sid_model::SynthNoteParams::new(s.midi_pitch, s.gate_sec as f64, 1.0, 1), Some(&f_lp10), false, true);
            let n = w1.len().min(w2.len()).min(wn.len());
            let mut w_clean = Vec::with_capacity(n);
            let mut w_dirty = Vec::with_capacity(n);
            for i in 0..n {
                let c = (15.0 * w1[i] + 10.0 * w2[i]) / 25.0;
                w_clean.push(c);
                w_dirty.push((15.0 * w1[i] + 10.0 * w2[i] + 4.0 * wn[i]) / 29.0);
            }
            let ep = ep1.max(ep2);
            let rf = compute_audio_features(&w_clean, sr, s.midi_pitch, Some(s.gate_sec as f64), ep);
            let cf = rf.clone();
            let df = compute_audio_features(&w_dirty, sr, s.midi_pitch, Some(s.gate_sec as f64), ep);
            assert!(
                df.sub_rumble > rf.sub_rumble + 0.004,
                "Expected LP $10 noise layer to raise sub_rumble (dirty={}, ref={})",
                df.sub_rumble, rf.sub_rumble
            );
            ref_feats.push(rf);
            clean_feats.push(cf);
            dirty_feats.push(df);
        }

        let loss_clean = compute_patch_loss(&ref_feats, &clean_feats, &g_tonal, &[1.0, 1.0, 1.0], 0.0);
        let loss_dirty = compute_patch_loss(&ref_feats, &dirty_feats, &g_tonal, &[1.0, 1.0, 1.0], 0.0);
        assert!(
            loss_dirty > loss_clean + 0.01,
            "Expected continuous LP $10 noise layer on mid/short tonal patch to be penalized cleanly (dirty={loss_dirty:.5} vs clean={loss_clean:.5})"
        );
    }

    #[test]
    fn test_50hz_arpeggio_rejected_on_steady_organ() {
        let sr = 48_000u32;
        let gate_sec = 0.90f64;
        let total_sec = 1.25f64;
        let n_samp = (total_sec * sr as f64).round() as usize;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // 50 Hz 2-tick fifth arpeggio: wt=[11:00, 11:07], loop=0
        let mut g_arp = SidGenome {
            ad: 0x09,
            sr: 0xE6,
            firstwave: 0xFF,
            wt_len: 2,
            wt_loop: 0,
            ..SidGenome::default()
        };
        g_arp.wt_wave[0] = 0x11;
        g_arp.wt_note[0] = 0x00;
        g_arp.wt_wave[1] = 0x11;
        g_arp.wt_note[1] = 0x07;

        // Steady non-arpeggiating Triangle Organ patch
        let mut g_steady = g_arp;
        g_steady.wt_len = 1;
        g_steady.wt_loop = -1;
        g_steady.wt_wave[1] = 0;
        g_steady.wt_note[1] = 0;

        let pitches = [36i32, 60, 72];
        let mut ref_feats = Vec::new();
        let mut steady_feats = Vec::new();
        let mut arp_feats = Vec::new();

        for &p in &pitches {
            // Steady organ reference with H1 + H3 harmonic partials
            let f0 = crate::sid_model::midi_pitch_to_hz(p);
            let mut w_ref = vec![0.0f32; n_samp];
            for (i, out) in w_ref.iter_mut().enumerate() {
                let t = i as f64 / sr as f64;
                let env = if t < 0.015 {
                    t / 0.015
                } else if t <= gate_sec {
                    1.0
                } else {
                    (1.0 - (t - gate_sec) / 0.20).max(0.0)
                };
                *out = (env * (0.75 * (2.0 * std::f64::consts::PI * f0 * t).sin()
                    + 0.45 * (2.0 * std::f64::consts::PI * 3.0 * f0 * t).sin())) as f32;
            }
            let rf = compute_audio_features(&w_ref, sr, p, Some(gate_sec), 1.0);
            let (ws, eps) = renderer.synthesize_genome_ex(&g_steady, crate::sid_model::SynthNoteParams::new(p, gate_sec, 0.85, 1), None, true, true);
            let fs = compute_audio_features(&ws, sr, p, Some(gate_sec), eps);
            let (wa, epa) = renderer.synthesize_genome_ex(&g_arp, crate::sid_model::SynthNoteParams::new(p, gate_sec, 0.85, 1), None, true, true);
            let fa = compute_audio_features(&wa, sr, p, Some(gate_sec), epa);
            assert!(
                fa.tick_spec_flux > rf.tick_spec_flux * 2.0 + 0.10,
                "50Hz arpeggio must dramatically raise tick_spec_flux at pitch {p} (arp={}, ref={})",
                fa.tick_spec_flux, rf.tick_spec_flux
            );
            assert!(
                fa.tick_spec_flux > fs.tick_spec_flux * 2.0 + 0.10,
                "50Hz arpeggio must exceed steady synth tick_spec_flux at pitch {p} (arp={}, steady={})",
                fa.tick_spec_flux, fs.tick_spec_flux
            );
            ref_feats.push(rf);
            steady_feats.push(fs);
            arp_feats.push(fa);
        }

        let loss_steady = compute_patch_loss(&ref_feats, &steady_feats, &g_steady, &[0.85, 0.85, 0.85], 0.0);
        let loss_arp = compute_patch_loss(&ref_feats, &arp_feats, &g_arp, &[0.85, 0.85, 0.85], 0.0);
        assert!(
            loss_arp > loss_steady + 1.0,
            "Steady patch ({loss_steady:.4}) must cleanly beat 50Hz fifth arpeggio ({loss_arp:.4}) purely via audio metrics"
        );

        // Also verify slower 10 Hz / 5-tick held fifth arpeggio: wt=[11:00, 02:80, 11:07, 01:80], loop=0
        let mut g_arp5 = g_steady;
        g_arp5.wt_len = 4;
        g_arp5.wt_loop = 0;
        g_arp5.wt_wave = [0x11, 0x02, 0x11, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        g_arp5.wt_note = [0x00, 0x80, 0x07, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        let mut arp5_feats = Vec::new();
        for (i, &p) in pitches.iter().enumerate() {
            let (wa5, epa5) = renderer.synthesize_genome_ex(&g_arp5, crate::sid_model::SynthNoteParams::new(p, gate_sec, 0.85, 1), None, true, true);
            let fa5 = compute_audio_features(&wa5, sr, p, Some(gate_sec), epa5);
            assert!(
                fa5.tick_spec_flux > ref_feats[i].tick_spec_flux * 1.15 + 0.04
                    || fa5.spec_roughness > ref_feats[i].spec_roughness * 2.0 + 0.04,
                "5-tick held fifth arpeggio must trigger tick_spec_flux or spec_roughness at pitch {p} (arp5 tflux={}, rough={} vs ref {}, {})",
                fa5.tick_spec_flux, fa5.spec_roughness, ref_feats[i].tick_spec_flux, ref_feats[i].spec_roughness
            );
            arp5_feats.push(fa5);
        }
        let loss_arp5 = compute_patch_loss(&ref_feats, &arp5_feats, &g_arp5, &[0.85, 0.85, 0.85], 0.0);
        assert!(
            loss_arp5 > loss_steady + 1.0,
            "Steady patch ({loss_steady:.4}) must cleanly beat 5-tick held fifth arpeggio ({loss_arp5:.4})"
        );
    }

    #[test]
    fn test_ffi_eval_cross_sid_loss_ex_parity() {
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g1 = SidGenome {
            ad: 0x09,
            sr: 0xA6,
            wt_len: 1,
            ..SidGenome::default()
        };
        g1.wt_wave[0] = 0x21;
        let f1 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x58,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let mut g2 = g1;
        g2.wt_wave[0] = 0x41;
        g2.pt_init = 0x0580;
        let f2 = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x42,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let mut g3 = g1;
        g3.wt_wave[0] = 0x11;
        g3.wt_note[0] = 0x0C;
        let f3 = FilterSpec::default();

        let samples = vec![
            NoteSample { midi_pitch: 55, gate_sec: 0.25, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 64, gate_sec: 0.25, velocity_dyn: 0.85 },
        ];
        let mut ref_wavs: Vec<Vec<f32>> = Vec::new();
        let mut ref_feats: Vec<AudioFeatures> = Vec::new();
        for s in &samples {
            let wav = render_fallback_probe(&[0], s.midi_pitch, s.gate_sec, s.gate_sec + 0.30, sr, false);
            ref_feats.push(compute_audio_features(&wav, sr, s.midi_pitch, Some(s.gate_sec as f64), 1.0));
            ref_wavs.push(wav);
        }
        let wav_ptrs: Vec<*const f32> = ref_wavs.iter().map(|w| w.as_ptr()).collect();
        let wav_lens: Vec<usize> = ref_wavs.iter().map(|w| w.len()).collect();

        // 1. 1-layer parity with chipforge_eval_loss_ex (1V filtered + Same-Chip 2V)
        for vmode in [1i32, 2] {
            let l_single = unsafe {
                chipforge_eval_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &g1,
                    &f1,
                    sr,
                    0,
                    1,
                    vmode,
                    0.0,
                    1,
                    0,
                )
            };
            let det = [0.0f32];
            let vol = [15u8];
            let l_cross1 = unsafe {
                chipforge_eval_cross_sid_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &g1,
                    &f1,
                    det.as_ptr(),
                    vol.as_ptr(),
                    1,
                    sr,
                    0,
                    1,
                    vmode,
                    0.0,
                    1,
                    0,
                )
            };
            assert_eq!(l_single.to_bits(), l_cross1.to_bits(), "1-layer FFI mismatch for voices_mode={vmode}");
        }

        // 2. 2-layer and 3-layer parity against autotune::render_cross_sid_mix + compute_patch_loss
        let genomes = [g1, g2, g3];
        let filters = [f1, f2, f3];
        let detunes = [0.0f32, 7.5, -5.0];
        let vols = [15u8, 10, 6];
        for n_layers in [2usize, 3] {
            let mut layer_refs = Vec::with_capacity(n_layers);
            for k in 0..n_layers {
                let fo = (filters[k].filt_enabled != 0).then_some(&filters[k]);
                layer_refs.push((&genomes[k], fo, detunes[k], vols[k]));
            }
            let mut cand_feats = Vec::with_capacity(samples.len());
            let mut dyns = Vec::with_capacity(samples.len());
            for s in &samples {
                let (mix, ep) = render_cross_sid_mix(&layer_refs, s, &renderer, true);
                cand_feats.push(compute_audio_features(&mix, sr, s.midi_pitch, Some(s.gate_sec as f64), ep));
                dyns.push(s.velocity_dyn);
            }
            let extra_gs: Vec<&SidGenome> = genomes[1..n_layers].iter().collect();
            let expected = compute_patch_loss(&ref_feats, &cand_feats, &g1, &dyns, 0.0)
                + crate::loss::eval_fine_am_ring_penalty(&ref_feats, &cand_feats)
                + crate::loss::compute_extra_layers_pitch_penalty(&ref_feats, &extra_gs);
            let got = unsafe {
                chipforge_eval_cross_sid_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    detunes.as_ptr(),
                    vols.as_ptr(),
                    n_layers,
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    0,
                )
            };
            assert!(got.is_finite() && got >= 0.0);
            assert_eq!(got.to_bits(), expected.to_bits(), "{n_layers}-layer Cross-SID loss parity mismatch");
        }
    }

    #[test]
    fn test_ffi_eval_drum_loss_ex_parity() {
        let sr = 48_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let g_body = SidGenome {
            role_ch: 2,
            ad: 0x09,
            sr: 0x08,
            firstwave: 0x09,
            wt_len: 2,
            wt_wave: [0x11, 0xF2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            wt_note: [0xA8, 0x20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            ..SidGenome::default()
        };

        let mut g_noise = SidGenome {
            role_ch: 2,
            ad: 0x07,
            sr: 0x06,
            firstwave: 0x09,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xD6;
        let f_noise = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0x68,
            filt_res: 2,
            filt_voice_mask: 0x07,
            ..Default::default()
        };

        let (y1, _) = renderer.synthesize_genome_with_len_ex(
            &g_body, 38, 0.20, 1.0, 1, None, true, true, Some(0.45),
        );
        let (y2, _) = renderer.synthesize_genome_with_len_ex(
            &g_noise, 38, 0.20, 1.0, 1, Some(&f_noise), true, true, Some(0.45),
        );
        let n = y1.len().min(y2.len());
        let ref_wav: Vec<f32> = (0..n).map(|i| (15.0 * y1[i] + 9.0 * y2[i]) / 24.0).collect();

        let sample = NoteSample { midi_pitch: 38, gate_sec: 0.20, velocity_dyn: 1.0 };
        let seed = SidGenome::default();

        // 1-layer optimize + FFI re-eval parity
        let mut out_1g = SidGenome::default();
        let mut out_1f = FilterSpec::default();
        let mut init_l = 0.0f32;
        let mut best_l = 0.0f32;
        let rc1 = unsafe {
            chipforge_optimize_drum_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed,
                40,
                1364,
                sr,
                0,
                1,
                1,
                &mut out_1g,
                &mut out_1f,
                &mut init_l,
                &mut best_l,
            )
        };
        assert_eq!(rc1, 0);
        let det1 = [0.0f32];
        let vol1 = [15u8];
        let eval_1 = unsafe {
            chipforge_eval_drum_loss_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &out_1g,
                &out_1f,
                det1.as_ptr(),
                vol1.as_ptr(),
                1,
                sr,
                0,
                1,
                1,
            )
        };
        assert!((eval_1 - best_l).abs() <= 1e-6, "1-layer drum eval mismatch: {eval_1} vs {best_l}");

        // 2-layer optimize + FFI re-eval parity
        let mut res2 = Drum2SidResult::default();
        let rc2 = unsafe {
            chipforge_optimize_drum_2sid_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                &seed,
                40,
                2026,
                sr,
                0,
                1,
                &mut res2,
            )
        };
        assert_eq!(rc2, 0);
        assert_eq!(res2.has_2sid, 1);
        let g2_arr = [res2.g1, res2.g2];
        let f2_arr = [res2.f1, res2.f2];
        let d2_arr = [0.0f32, res2.detune2_cents];
        let v2_arr = [15u8, res2.vol2];
        let eval_2 = unsafe {
            chipforge_eval_drum_loss_ex(
                ref_wav.as_ptr(),
                ref_wav.len(),
                &sample,
                g2_arr.as_ptr(),
                f2_arr.as_ptr(),
                d2_arr.as_ptr(),
                v2_arr.as_ptr(),
                2,
                sr,
                0,
                1,
                1,
            )
        };
        assert!((eval_2 - res2.loss_2sid).abs() <= 1e-6, "2-layer drum eval mismatch: {eval_2} vs {}", res2.loss_2sid);
    }

    #[test]
    fn test_q1_early_pitch_jump_and_held_wt_note_penalized() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_ref = SidGenome {
            ad: 0x09,
            sr: 0xF8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_ref.wt_wave[0] = 0x41;
        g_ref.wt_note[0] = 0x00;

        let mut g_jump = g_ref;
        g_jump.wt_len = 3;
        g_jump.wt_wave[..3].copy_from_slice(&[0x41, 0x0B, 0x41]);
        g_jump.wt_note[..3].copy_from_slice(&[0x03, 0x80, 0x00]);

        let (w_ref, p_ref) = renderer.synthesize_genome(&g_ref, crate::sid_model::SynthNoteParams::new(60, 0.70, 1.0, 1), None, true);
        let (w_jump, p_jump) = renderer.synthesize_genome(&g_jump, crate::sid_model::SynthNoteParams::new(60, 0.70, 1.0, 1), None, true);
        let f_ref = compute_audio_features(&w_ref, sr, 60, Some(0.70), p_ref);
        let f_jump = compute_audio_features(&w_jump, sr, 60, Some(0.70), p_jump);

        assert!(
            f_ref.early_pitch_dev_st < 0.6,
            "steady reference should have ~0 early_pitch_dev_st, got {}",
            f_ref.early_pitch_dev_st
        );
        assert!(
            f_jump.early_pitch_dev_st >= 2.5,
            "+3 HT jump should be detected in early_pitch_dev_st, got {}",
            f_jump.early_pitch_dev_st
        );

        let loss_ref = compute_patch_loss(std::slice::from_ref(&f_ref), std::slice::from_ref(&f_ref), &g_ref, &[1.0], 0.0);
        let loss_jump = compute_patch_loss(&[f_ref], &[f_jump], &g_jump, &[1.0], 0.0);
        assert!(
            loss_jump > loss_ref + 5.0,
            "+3 HT early jump must be strongly penalized: loss_jump={loss_jump} vs loss_ref={loss_ref}"
        );
    }

    #[test]
    fn test_q2_seashore_release_slope_penalizes_abrupt_drop() {
        let sr = 22050u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_slow = SidGenome {
            ad: 0x49,
            sr: 0xFA, // R = 10 slow release tail
            wt_len: 1,
            ..SidGenome::default()
        };
        g_slow.wt_wave[0] = 0x81;

        let mut g_abrupt = g_slow;
        g_abrupt.sr = 0xF4; // R = 4 (114 ms abrupt drop)

        let (w_ref, p_ref) = renderer.synthesize_genome(&g_slow, crate::sid_model::SynthNoteParams::new(60, 0.45, 1.0, 1), None, true);
        let (w_abrupt, p_abrupt) = renderer.synthesize_genome(&g_abrupt, crate::sid_model::SynthNoteParams::new(60, 0.45, 1.0, 1), None, true);
        let f_ref = compute_audio_features(&w_ref, sr, 60, Some(0.45), p_ref);
        let f_abrupt = compute_audio_features(&w_abrupt, sr, 60, Some(0.45), p_abrupt);

        let loss_self = compute_patch_loss(std::slice::from_ref(&f_ref), std::slice::from_ref(&f_ref), &g_slow, &[1.0], 0.0);
        let loss_abrupt = compute_patch_loss(&[f_ref], &[f_abrupt], &g_abrupt, &[1.0], 0.0);
        assert!(
            loss_abrupt > loss_self + 0.15,
            "abrupt R=4 release must be penalized against slow R=10 tail: loss_abrupt={loss_abrupt} vs loss_self={loss_self}"
        );
    }

    #[test]
    fn test_discover_and_search_options_ffi_layouts() {
        assert_eq!(std::mem::size_of::<SearchOptions>(), 32);
        assert_eq!(std::mem::offset_of!(SearchOptions, enable_greenfield), 22);
        assert_eq!(std::mem::offset_of!(SearchOptions, target_loss), 24);
        assert_eq!(std::mem::offset_of!(SearchOptions, skip_coarse_sweep), 28);
        assert_eq!(std::mem::size_of::<NativeDiscoverHit>(), 176);
        assert_eq!(std::mem::offset_of!(NativeDiscoverHit, patch_hash), 8);
        assert_eq!(std::mem::offset_of!(NativeDiscoverHit, genome), 16);
        assert_eq!(std::mem::size_of::<autotune::DiscoverMultiHit>(), 504);
        assert_eq!(std::mem::offset_of!(autotune::DiscoverMultiHit, combo_hash), 16);
        assert_eq!(std::mem::offset_of!(autotune::DiscoverMultiHit, g1), 24);

        // FFI invalid input guards should return -1 without panicking
        unsafe {
            assert_eq!(chipforge_extract_ref_erb_sig(std::ptr::null(), 100, 22050, 60, 0.8, std::ptr::null_mut()), -1);
            let sig = [0.0f32; 444];
            let mut hit = std::mem::MaybeUninit::<NativeDiscoverHit>::uninit();
            assert_eq!(
                chipforge_discover_score_batch(1, 16, 60, 0.8, 1.24, 0, 0, 1, sig.as_ptr(), 1, 10.0, hit.as_mut_ptr(), 4),
                -1
            );
            assert_eq!(
                chipforge_discover_score_batch(1, 16, 60, 0.8, 1.24, 22050, 0, 1, sig.as_ptr(), i32::MAX, 10.0, hit.as_mut_ptr(), 4),
                -1
            );
        }
    }

    #[test]
    fn test_chipforge_eval_genome_loss_batch_ex_parity() {
        let sr = 48_000u32;
        let samples = [
            NoteSample { midi_pitch: 55, gate_sec: 0.25, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 64, gate_sec: 0.25, velocity_dyn: 0.85 },
        ];
        let mut ref_wavs: Vec<Vec<f32>> = Vec::with_capacity(samples.len());
        for (idx, s) in samples.iter().enumerate() {
            let mut wav = render_fallback_probe(&[0], s.midi_pitch, s.gate_sec, s.gate_sec + 0.30, sr, false);
            if idx == 0 {
                // Add a short silent preroll to exercise enable_onset_align == 1 parity
                let mut padded = vec![0.0f32; 480];
                padded.extend_from_slice(&wav);
                wav = padded;
            }
            ref_wavs.push(wav);
        }
        let wav_ptrs: Vec<*const f32> = ref_wavs.iter().map(|w| w.as_ptr()).collect();
        let wav_lens: Vec<usize> = ref_wavs.iter().map(|w| w.len()).collect();

        let mut g_dry1 = SidGenome {
            ad: 0x09,
            sr: 0xA6,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_dry1.wt_wave[0] = 0x21;

        let mut g_dry2 = g_dry1;
        g_dry2.wt_wave[0] = 0x41;
        g_dry2.pt_init = 0x0580;

        let mut g_filt1 = g_dry1;
        g_filt1.ad = 0x17;
        g_filt1.sr = 0xC5;

        let mut g_filt2 = g_dry2;
        g_filt2.ad = 0x08;
        g_filt2.sr = 0x84;

        let f_dry = FilterSpec::default();
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x48,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let f_bp_env = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xA0,
            filt_cutoff: 0x64,
            filt_res: 6,
            filt_voice_mask: 0x07,
            filt_env_start: 0xB0,
            filt_env_ticks: 8,
            filt_env_step: -6,
            ..Default::default()
        };

        let genomes = [g_dry1, g_dry2, g_filt1, g_filt2];
        let filters = [f_dry, f_dry, f_lp, f_bp_env];
        let mut batch_losses = vec![-999.0f32; genomes.len()];

        let rc = unsafe {
            chipforge_eval_genome_loss_batch_ex(
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                samples.as_ptr(),
                samples.len(),
                genomes.as_ptr(),
                filters.as_ptr(),
                genomes.len(),
                sr,
                0,
                1,
                1,
                0.25,
                1,
                1,
                batch_losses.as_mut_ptr(),
            )
        };
        assert_eq!(rc, 0);

        for i in 0..genomes.len() {
            let single = unsafe {
                chipforge_eval_loss_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    &genomes[i],
                    &filters[i],
                    sr,
                    0,
                    1,
                    1,
                    0.25,
                    1,
                    1,
                )
            };
            assert!(single.is_finite() && single >= 0.0, "single loss invalid for pair {i}: {single}");
            assert!(batch_losses[i].is_finite() && batch_losses[i] >= 0.0, "batch loss invalid for pair {i}: {}", batch_losses[i]);
            assert!(
                (batch_losses[i] - single).abs() < 1e-6,
                "pair {i} batch vs single mismatch: batch={} single={single}",
                batch_losses[i]
            );
        }

        // Invalid-arg guards must return -1 without panicking
        unsafe {
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    std::ptr::null(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    genomes.len(),
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    0,
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    genomes.len(),
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    65,
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    genomes.len(),
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    0,
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    65537,
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    genomes.len(),
                    0,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    genomes.len(),
                    sr,
                    0,
                    1,
                    1,
                    f32::NAN,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    std::ptr::null(),
                    genomes.len(),
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    batch_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_genome_loss_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    genomes.as_ptr(),
                    filters.as_ptr(),
                    genomes.len(),
                    sr,
                    0,
                    1,
                    1,
                    0.0,
                    1,
                    1,
                    std::ptr::null_mut(),
                ),
                -1
            );
        }
    }

    #[test]
    fn test_chipforge_optimize_instrument_multi_seed_pairs_ex() {
        let sr = 48_000u32;
        let samples = [
            NoteSample { midi_pitch: 55, gate_sec: 0.25, velocity_dyn: 0.85 },
            NoteSample { midi_pitch: 64, gate_sec: 0.25, velocity_dyn: 0.85 },
        ];
        let ref_wavs: Vec<Vec<f32>> = samples
            .iter()
            .map(|s| render_fallback_probe(&[0], s.midi_pitch, s.gate_sec, s.gate_sec + 0.30, sr, false))
            .collect();
        let wav_ptrs: Vec<*const f32> = ref_wavs.iter().map(|w| w.as_ptr()).collect();
        let wav_lens: Vec<usize> = ref_wavs.iter().map(|w| w.len()).collect();

        let mut g_dry1 = SidGenome {
            ad: 0x09,
            sr: 0xA6,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_dry1.wt_wave[0] = 0x21;

        let mut g_dry2 = g_dry1;
        g_dry2.wt_wave[0] = 0x41;
        g_dry2.pt_init = 0x0580;

        let mut g_filt1 = g_dry1;
        g_filt1.ad = 0x17;
        g_filt1.sr = 0xC5;

        let mut g_filt2 = g_dry2;
        g_filt2.ad = 0x08;
        g_filt2.sr = 0x84;

        let f_dry = FilterSpec::default();
        let f_lp = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x48,
            filt_res: 4,
            filt_voice_mask: 0x07,
            ..Default::default()
        };
        let f_bp_env = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xA0,
            filt_cutoff: 0x64,
            filt_res: 6,
            filt_voice_mask: 0x07,
            filt_env_start: 0xB0,
            filt_env_ticks: 8,
            filt_env_step: -6,
            ..Default::default()
        };

        let seed_genomes = [g_dry1, g_dry2, g_filt1, g_filt2];
        let seed_filters = [f_dry, f_dry, f_lp, f_bp_env];

        let opts = SearchOptions {
            restarts: 4,
            population: 1,
            parallel_restarts: 1,
            skip_coarse_sweep: 1,
            use_neural_seeds: 0,
            enable_analytical_seeds: 0,
            wildcard_pct: 0,
            enable_coord_polish: 1,
            enable_aa_decimation: 1,
            enable_onset_align: 1,
            enable_48k_polish: 1,
            max_inner_threads: 1,
            ..SearchOptions::default()
        };

        let mut init_losses = vec![f32::INFINITY; seed_genomes.len()];
        let init_rc = unsafe {
            chipforge_eval_genome_loss_batch_ex(
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                samples.as_ptr(),
                samples.len(),
                seed_genomes.as_ptr(),
                seed_filters.as_ptr(),
                seed_genomes.len(),
                sr,
                0,
                1,
                1,
                0.0,
                opts.enable_aa_decimation,
                opts.enable_onset_align,
                init_losses.as_mut_ptr(),
            )
        };
        assert_eq!(init_rc, 0);
        let min_init_loss = init_losses
            .iter()
            .copied()
            .filter(|v| v.is_finite())
            .fold(f32::INFINITY, f32::min);
        assert!(min_init_loss.is_finite());

        let task_seed = 0x5041_4952_5345_4544u64;
        let mut best_g1 = SidGenome::default();
        let mut best_f1 = FilterSpec::default();
        let mut best_l1 = f32::INFINITY;
        let rc1 = unsafe {
            chipforge_optimize_instrument_multi_seed_pairs_ex(
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                samples.as_ptr(),
                samples.len(),
                seed_genomes.as_ptr(),
                seed_filters.as_ptr(),
                seed_genomes.len(),
                48,
                task_seed,
                1,
                sr,
                0,
                1,
                0.0,
                &opts,
                &mut best_g1,
                &mut best_f1,
                &mut best_l1,
            )
        };
        assert_eq!(rc1, 0);
        assert!(best_l1.is_finite() && best_l1 >= 0.0);
        assert!(
            best_l1 <= min_init_loss + 1e-6,
            "optimized pair loss ({best_l1}) must not exceed min_init_loss ({min_init_loss})"
        );

        // Determinism check with identical task_seed
        let mut best_g2 = SidGenome::default();
        let mut best_f2 = FilterSpec::default();
        let mut best_l2 = f32::INFINITY;
        let rc2 = unsafe {
            chipforge_optimize_instrument_multi_seed_pairs_ex(
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                samples.as_ptr(),
                samples.len(),
                seed_genomes.as_ptr(),
                seed_filters.as_ptr(),
                seed_genomes.len(),
                48,
                task_seed,
                1,
                sr,
                0,
                1,
                0.0,
                &opts,
                &mut best_g2,
                &mut best_f2,
                &mut best_l2,
            )
        };
        assert_eq!(rc2, 0);
        assert_eq!(best_g1, best_g2, "best genome must be deterministic for identical task_seed");
        assert_eq!(best_f1, best_f2, "best filter must be deterministic for identical task_seed");
        assert_eq!(best_l1, best_l2, "best loss must be deterministic for identical task_seed");

        // Invalid-arg guards must return -1 without panicking
        unsafe {
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    std::ptr::null(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    0,
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    65,
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    0,
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    65,
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    std::ptr::null(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    std::ptr::null(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    0,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    f32::NAN,
                    &opts,
                    &mut best_g1,
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    std::ptr::null_mut(),
                    &mut best_f1,
                    &mut best_l1,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_pairs_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    samples.len(),
                    seed_genomes.as_ptr(),
                    seed_filters.as_ptr(),
                    seed_genomes.len(),
                    48,
                    task_seed,
                    1,
                    sr,
                    0,
                    1,
                    0.0,
                    &opts,
                    &mut best_g1,
                    std::ptr::null_mut(),
                    &mut best_l1,
                ),
                -1
            );
        }
    }

    #[test]
    fn test_inband_flatness_rejects_triangle_chord_on_lowmid_broadband_drum() {
        use crate::loss::compute_patch_loss_ms;
        let sr = 48_000u32;
        let gate_sec = 0.70f64;
        let midi_pitch = 48i32; // C3 = 130.8 Hz
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let total_samples = ((gate_sec + 0.35) * sr as f64).round() as usize;

        // Synthetic 50..1500 Hz decaying broadband noise burst (mimicking Taiko Drum)
        let mut rng_state = 0x9E37_79B9_7F4A_7C15u64;
        let mut next_noise = || -> f32 {
            rng_state = rng_state.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            let v = ((rng_state >> 33) as f32) / (u32::MAX as f32 / 2.0) - 0.5;
            v * 2.0
        };
        let biquad_lp = |buf: &mut [f32], fc_hz: f64| {
            let w0 = 2.0 * std::f64::consts::PI * fc_hz / sr as f64;
            let alpha = w0.sin() / (2.0 * std::f64::consts::FRAC_1_SQRT_2);
            let cos_w0 = w0.cos();
            let a0 = 1.0 + alpha;
            let b0 = ((1.0 - cos_w0) * 0.5) / a0;
            let b1 = (1.0 - cos_w0) / a0;
            let b2 = b0;
            let a1 = (-2.0 * cos_w0) / a0;
            let a2 = (1.0 - alpha) / a0;
            let (mut x1, mut x2, mut y1, mut y2) = (0.0f64, 0.0f64, 0.0f64, 0.0f64);
            for s in buf.iter_mut() {
                let x0 = *s as f64;
                let y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                x2 = x1; x1 = x0; y2 = y1; y1 = y0;
                *s = y0 as f32;
            }
        };
        let biquad_hp = |buf: &mut [f32], fc_hz: f64| {
            let w0 = 2.0 * std::f64::consts::PI * fc_hz / sr as f64;
            let alpha = w0.sin() / (2.0 * std::f64::consts::FRAC_1_SQRT_2);
            let cos_w0 = w0.cos();
            let a0 = 1.0 + alpha;
            let b0 = ((1.0 + cos_w0) * 0.5) / a0;
            let b1 = -(1.0 + cos_w0) / a0;
            let b2 = b0;
            let a1 = (-2.0 * cos_w0) / a0;
            let a2 = (1.0 - alpha) / a0;
            let (mut x1, mut x2, mut y1, mut y2) = (0.0f64, 0.0f64, 0.0f64, 0.0f64);
            for s in buf.iter_mut() {
                let x0 = *s as f64;
                let y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                x2 = x1; x1 = x0; y2 = y1; y1 = y0;
                *s = y0 as f32;
            }
        };

        let mut drum_ref = Vec::with_capacity(total_samples);
        for _ in 0..total_samples {
            drum_ref.push(next_noise());
        }
        biquad_hp(&mut drum_ref, 55.0);
        biquad_lp(&mut drum_ref, 1250.0);
        biquad_lp(&mut drum_ref, 1250.0);
        let mut pk = 1e-6f32;
        for (i, s) in drum_ref.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            let env = (-t / 0.14).exp() as f32 * (t / 0.004).min(1.0) as f32;
            *s *= env;
            pk = pk.max(s.abs());
        }
        for s in drum_ref.iter_mut() {
            *s *= 0.95 / pk;
        }
        let f_drum = compute_audio_features(&drum_ref, sr, midi_pitch, Some(gate_sec), 0.95);

        // Candidate A: Tonal Triangle chord (3-note triad on Triangle 0x11) with envelope matched to drum_ref
        let mut g_tri = SidGenome {
            ad: 0x06,
            sr: 0x00,
            gatetimer: 0x02,
            firstwave: 0xFF,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_tri.wt_wave[0] = 0x11;
        let (w_tri_root, ep_r) = renderer.synthesize_genome_ex(&g_tri, crate::sid_model::SynthNoteParams::new(midi_pitch, gate_sec, 1.0, 1), None, false, true);
        let (w_tri_3rd, ep_3) = renderer.synthesize_genome_ex(&g_tri, crate::sid_model::SynthNoteParams::new(midi_pitch + 4, gate_sec, 1.0, 1), None, false, true);
        let (w_tri_5th, ep_5) = renderer.synthesize_genome_ex(&g_tri, crate::sid_model::SynthNoteParams::new(midi_pitch + 7, gate_sec, 1.0, 1), None, false, true);
        let n_tri = w_tri_root.len().min(w_tri_3rd.len()).min(w_tri_5th.len());
        let mut w_tri_chord: Vec<f32> = (0..n_tri)
            .map(|i| (w_tri_root[i] + w_tri_3rd[i] + w_tri_5th[i]) / 3.0)
            .collect();
        let tri_pk = w_tri_chord.iter().copied().fold(0.0f32, |m, v| m.max(v.abs())).max(1e-6);
        for s in w_tri_chord.iter_mut() {
            *s *= 0.95 / tri_pk;
        }
        let f_tri = compute_audio_features(
            &w_tri_chord,
            sr,
            midi_pitch,
            Some(gate_sec),
            ep_r.max(ep_3).max(ep_5),
        );

        // Candidate B: Broadband percussive SID noise patch with high-clocked LFSR + LP filter (~1 kHz)
        let mut g_noise = SidGenome {
            ad: 0x06,
            sr: 0x00,
            gatetimer: 0x02,
            firstwave: 0xFF,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0x30;
        let f_lp_drum = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x14,
            filt_res: 2,
            filt_voice_mask: 0x01,
            ..FilterSpec::default()
        };
        let (w_noise, ep_n) = renderer.synthesize_genome_ex(
            &g_noise, crate::sid_model::SynthNoteParams::new(midi_pitch, gate_sec, 1.0, 1), Some(&f_lp_drum), false, true,);
        let f_noise = compute_audio_features(&w_noise, sr, midi_pitch, Some(gate_sec), ep_n);

        assert!(
            f_drum.early_flatness < 0.20,
            "Expected global 50..10500Hz early_flatness on dark low-mid drum to stay low (<0.20), got {:.4}",
            f_drum.early_flatness
        );
        assert!(
            f_drum.early_band_flatness - f_tri.early_band_flatness > 0.35,
            "Expected active-span flatness of low-mid broadband drum ({:.4}) to exceed Triangle chord ({:.4}) by > 0.35",
            f_drum.early_band_flatness, f_tri.early_band_flatness
        );

        let loss_tri = compute_patch_loss_ms(std::slice::from_ref(&f_drum), &[f_tri], &g_tri, &[1.0], 0.0, 1);
        let loss_noise = compute_patch_loss_ms(&[f_drum], &[f_noise], &g_noise, &[1.0], 0.0, 1);
        assert!(
            loss_tri > loss_noise + 0.50,
            "Expected tonal Triangle chord loss ({loss_tri:.4}) to significantly exceed percussive SID noise loss ({loss_noise:.4})"
        );
    }

    #[test]
    fn test_interharm_peak_and_am_mod_slow_distinguish_detuned_peak_and_flat_amp() {
        let sr = 48000u32;
        let gate_sec = 0.80f64;
        let midi_pitch = 60i32; // C4 = 261.6256 Hz
        let f0 = 440.0f64 * 2.0f64.powf((midi_pitch as f64 - 69.0) / 12.0);
        let dur_sec = 1.05f64;
        let n_samp = (sr as f64 * dur_sec) as usize;
        let two_pi = 2.0f64 * std::f64::consts::PI;

        // Clean harmonic reference (1st + 0.5*2nd + 0.25*3rd) with 5.0 Hz slow amplitude modulation (e.g. Flute/Bassoon)
        let mut ref_wav = vec![0.0f32; n_samp];
        for (i, slot) in ref_wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            let env = if t < 0.03 {
                t / 0.03
            } else if t < gate_sec {
                1.0
            } else {
                ((dur_sec - t) / (dur_sec - gate_sec)).max(0.0)
            };
            let am = 1.0 + 0.28 * (two_pi * 5.0 * t).sin();
            let sig = (two_pi * f0 * t).sin()
                + 0.45 * (two_pi * 2.0 * f0 * t).sin()
                + 0.20 * (two_pi * 3.0 * f0 * t).sin();
            *slot = (0.45 * env * am * sig) as f32;
        }
        let f_ref = compute_audio_features(&ref_wav, sr, midi_pitch, Some(gate_sec), 0.95);

        // Candidate A: Same harmonic balance + 5 Hz AM, PLUS a stray interharmonic resonant peak at 1.47 * f0 (~384.6 Hz, dead-center valley)
        let mut cand_inter = vec![0.0f32; n_samp];
        for (i, slot) in cand_inter.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            let env = if t < 0.03 {
                t / 0.03
            } else if t < gate_sec {
                1.0
            } else {
                ((dur_sec - t) / (dur_sec - gate_sec)).max(0.0)
            };
            let am = 1.0 + 0.28 * (two_pi * 5.0 * t).sin();
            let sig = (two_pi * f0 * t).sin()
                + 0.45 * (two_pi * 2.0 * f0 * t).sin()
                + 0.20 * (two_pi * 3.0 * f0 * t).sin()
                + 0.45 * (two_pi * 1.47 * f0 * t).sin();
            *slot = (0.42 * env * am * sig) as f32;
        }
        let f_inter = compute_audio_features(&cand_inter, sr, midi_pitch, Some(gate_sec), 0.95);

        // Candidate B: Clean harmonics, but completely flat envelope (no 5 Hz AM)
        let mut cand_flat = vec![0.0f32; n_samp];
        for (i, slot) in cand_flat.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            let env = if t < 0.03 {
                t / 0.03
            } else if t < gate_sec {
                1.0
            } else {
                ((dur_sec - t) / (dur_sec - gate_sec)).max(0.0)
            };
            let sig = (two_pi * f0 * t).sin()
                + 0.45 * (two_pi * 2.0 * f0 * t).sin()
                + 0.20 * (two_pi * 3.0 * f0 * t).sin();
            *slot = (0.45 * env * sig) as f32;
        }
        let f_flat = compute_audio_features(&cand_flat, sr, midi_pitch, Some(gate_sec), 0.95);

        assert!(
            f_ref.am_mod_slow > 0.12 && f_ref.am_mod_slow > f_flat.am_mod_slow + 0.10,
            "Expected 5 Hz AM reference am_mod_slow ({:.4}) to clearly exceed flat-envelope candidate ({:.4})",
            f_ref.am_mod_slow, f_flat.am_mod_slow
        );
        assert!(
            f_inter.interharm_peak > f_ref.interharm_peak + 0.25,
            "Expected interharmonic resonant peak candidate interharm_peak ({:.4}) to strongly exceed clean harmonic ref ({:.4})",
            f_inter.interharm_peak, f_ref.interharm_peak
        );

        let g_dummy = SidGenome::default();
        let loss_self = compute_patch_loss_ms(
            std::slice::from_ref(&f_ref),
            std::slice::from_ref(&f_ref),
            &g_dummy,
            &[0.95],
            0.0,
            1,
        );
        let loss_inter = compute_patch_loss_ms(
            std::slice::from_ref(&f_ref),
            std::slice::from_ref(&f_inter),
            &g_dummy,
            &[0.95],
            0.0,
            1,
        );
        let loss_flat = compute_patch_loss_ms(
            std::slice::from_ref(&f_ref),
            std::slice::from_ref(&f_flat),
            &g_dummy,
            &[0.95],
            0.0,
            1,
        );
        assert!(
            loss_inter > loss_self + 0.25,
            "Expected interharmonic resonant peak loss ({loss_inter:.4}) to exceed self-loss ({loss_self:.4})"
        );
        assert!(
            loss_flat > loss_self + 0.10,
            "Expected missing 5 Hz slow-AM loss ({loss_flat:.4}) to exceed self-loss ({loss_self:.4})"
        );
    }

    #[test]
    fn test_chipforge_polish_ringmod_seeds_ex() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let sr = 24000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut target_g = SidGenome {
            ad: 0x09,
            sr: 0xA8,
            wt_len: 2,
            ..SidGenome::default()
        };
        target_g.wt_wave[0] = 0x81;
        target_g.wt_note[0] = 0xB0;
        target_g.wt_wave[1] = 0x15; // Tri + RingMod
        target_g.wt_note[1] = 0x00;
        target_g.ring_mod_ratio = 1.498;
        let (ref_wav, _) = renderer.synthesize_genome_with_len_exact_ex(
            &target_g, 60, 0.25, 1.0, 1, None, true, false, None, None,
        );
        let samples = [NoteSample {
            midi_pitch: 60,
            gate_sec: 0.25,
            velocity_dyn: 1.0,
        }];
        let wav_ptrs = [ref_wav.as_ptr()];
        let wav_lens = [ref_wav.len()];
        let opts = SearchOptions::default();

        // 1) Seed with ModBits on row 1 (multi-row RingMod) must be polished, keep ModBits, and improve loss
        let ref_feat = compute_audio_features(&ref_wav, sr, 60, Some(0.25), 1.0);
        let mut rm_seed = target_g;
        rm_seed.ring_mod_ratio = 1.40;
        rm_seed.ad = 0x08;
        let (seed_wav, _) = renderer.synthesize_genome_with_len_exact_ex(
            &rm_seed, 60, 0.25, 1.0, 1, None, true, false, None, None,
        );
        let seed_feat = compute_audio_features(&seed_wav, sr, 60, Some(0.25), 1.0);
        let init_loss = crate::loss::compute_patch_loss(
            std::slice::from_ref(&ref_feat),
            std::slice::from_ref(&seed_feat),
            &rm_seed,
            &[1.0],
            0.0,
        );
        let seed_genomes = [rm_seed];
        let seed_filters = [FilterSpec::default()];
        let mut out_g = SidGenome::default();
        let mut out_f = FilterSpec::default();
        let mut out_l = f32::INFINITY;
        let rc = unsafe {
            chipforge_polish_ringmod_seeds_ex(
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                samples.as_ptr(),
                samples.len(),
                seed_genomes.as_ptr(),
                seed_filters.as_ptr(),
                seed_genomes.len(),
                sr,
                0,
                1,
                0.0,
                &opts,
                &mut out_g,
                &mut out_f,
                &mut out_l,
            )
        };
        assert_eq!(rc, 0);
        assert!(
            out_l.is_finite() && out_l >= 0.0 && out_l < init_loss,
            "Polished RingMod seed must improve over initial loss ({init_loss:.4}), got {out_l:.4}"
        );
        if crate::cuda_backend::global_cuda_engine().is_some() {
            assert!(
                out_l < 0.05,
                "GPU-polished RingMod seed must converge near target (< 0.05), got {out_l:.4}"
            );
        }
        let n_rows = (out_g.wt_len as usize).min(16);
        assert!(
            (0..n_rows).any(|i| out_g.wt_wave[i] < 0xF0 && (out_g.wt_wave[i] & 0x06) != 0),
            "Polished RingMod seed must preserve modulator bits"
        );

        // 2) Seed without ModBits must be rejected (out_l == INFINITY)
        let mut non_rm_seed = SidGenome {
            wt_len: 1,
            ..SidGenome::default()
        };
        non_rm_seed.wt_wave[0] = 0x41;
        let non_rm_genomes = [non_rm_seed];
        let mut rej_g = SidGenome::default();
        let mut rej_f = FilterSpec::default();
        let mut rej_l = 0.0f32;
        let rc2 = unsafe {
            chipforge_polish_ringmod_seeds_ex(
                wav_ptrs.as_ptr(),
                wav_lens.as_ptr(),
                samples.as_ptr(),
                samples.len(),
                non_rm_genomes.as_ptr(),
                seed_filters.as_ptr(),
                non_rm_genomes.len(),
                sr,
                0,
                1,
                0.0,
                &opts,
                &mut rej_g,
                &mut rej_f,
                &mut rej_l,
            )
        };
        assert_eq!(rc2, 0);
        assert!(rej_l.is_infinite(), "Seed without modulator bits must return INFINITY");
    }

    #[test]
    fn test_compute_genome_pitch_penalty_portamento_tracking() {
        use crate::loss::compute_genome_pitch_penalty;

        let sr = 24000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);
        let mut g_ref = SidGenome {
            ad: 0x09,
            sr: 0xF8,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_ref.wt_wave[0] = 0x41;
        g_ref.wt_note[0] = 0x00;

        let (ref_wav, peak) = renderer.synthesize_genome(&g_ref, crate::sid_model::SynthNoteParams::new(60, 0.80, 1.0, 1), None, true);
        let mut ref_f = compute_audio_features(&ref_wav, sr, 60, Some(0.80), peak);
        assert!(ref_f.tonal_strength >= 0.40, "expected tonal_strength >= 0.40, got {}", ref_f.tonal_strength);
        assert!(ref_f.p95_pitch_dev_cents < 35.0, "expected p95_pitch_dev_cents < 35.0, got {}", ref_f.p95_pitch_dev_cents);
        ref_f.tonal_pitch_st = 0.0;
        ref_f.gate_frames = 40;

        let make_wt = |rows: &[(u8, u8)]| {
            let mut g = SidGenome {
                wt_len: rows.len() as u8,
                wt_loop: -1,
                ..SidGenome::default()
            };
            for (i, &(w, n)) in rows.iter().enumerate() {
                g.wt_wave[i] = w;
                g.wt_note[i] = n;
            }
            g
        };

        // Test 1: Permanent $F2 pitch drop held after $F1 00 stop must be strongly penalized (> 20.0)
        let g_perm_drop = make_wt(&[
            (0xF2, 0x41),
            (0x01, 0x80),
            (0xF1, 0x00),
            (0x09, 0x80),
            (0xF6, 0x06),
        ]);
        let pen_perm = compute_genome_pitch_penalty(&ref_f, &g_perm_drop);
        assert!(
            pen_perm > 20.0,
            "permanent $F2 pitch drop must be strongly penalized (> 20.0), got {pen_perm}"
        );

        // Test 2: Hardware-valid stopped 1-tick scoops with note reset back to 0x00 stay penalty-free (== 0.0)
        let g_scoop_reset_stop = make_wt(&[(0xF2, 0x41), (0x41, 0x00), (0xF1, 0x00)]);
        let pen_scoop_1 = compute_genome_pitch_penalty(&ref_f, &g_scoop_reset_stop);
        assert_eq!(
            pen_scoop_1, 0.0,
            "1-tick scoop with note reset + $F1 00 stop must remain penalty-free, got {pen_scoop_1}"
        );

        let g_scoop_stop_reset = make_wt(&[(0xF2, 0x41), (0xF1, 0x00), (0x41, 0x00)]);
        let pen_scoop_2 = compute_genome_pitch_penalty(&ref_f, &g_scoop_stop_reset);
        assert_eq!(
            pen_scoop_2, 0.0,
            "1-tick scoop with $F1 00 stop + note reset must remain penalty-free, got {pen_scoop_2}"
        );

        // Unstopped [(0xF2, 0x41), (0x41, 0x00)] keeps porta_speed active past wt_len (slides to 0 Hz in GT2)
        let g_unstopped = make_wt(&[(0xF2, 0x41), (0x41, 0x00)]);
        let pen_unstopped = compute_genome_pitch_penalty(&ref_f, &g_unstopped);
        assert!(
            pen_unstopped > 20.0,
            "unstopped $F2 without $F1 00 must be penalized (> 20.0), got {pen_unstopped}"
        );

        // Test 3: High pitch movement reference (e.g. Bird Tweet / Phone Ring) or octave-shifted ref stays penalty-free
        let mut ref_moving = ref_f.clone();
        ref_moving.p95_pitch_dev_cents = 50.0;
        assert_eq!(
            compute_genome_pitch_penalty(&ref_moving, &g_perm_drop),
            0.0,
            "high p95_pitch_dev_cents reference must bypass wt_held_pitch_loss"
        );

        let mut ref_oct = ref_f;
        ref_oct.tonal_pitch_st = 12.0;
        assert_eq!(
            compute_genome_pitch_penalty(&ref_oct, &g_perm_drop),
            0.0,
            "octave-shifted reference (tonal_pitch_st = 12.0) must bypass wt_held_pitch_loss"
        );
    }

    #[test]
    fn test_coarse_sweep_universal_archetypes() {
        let mut seed = SidGenome {
            wt_len: 1,
            ..SidGenome::default()
        };
        seed.wt_wave[0] = 0x41; // Non-noise seed to verify pure sustain-noise is always emitted
        seed.wt_note[0] = 0x00;

        let opts = SearchOptions::default();

        for &ms in &[1i32, 4i32] {
            let ms_scale = ms as f64;
            let d3 = ((3.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let d4 = ((4.0 * ms_scale).round() as i32).clamp(1, 15) as u8;
            let d5 = ((5.0 * ms_scale).round() as i32).clamp(1, 15) as u8;

            let cands = crate::autotune::generate_coarse_sweep_candidates_ex(&seed, ms, &opts);
            let has_wt = |rows: &[(u8, u8)]| -> bool {
                cands.iter().any(|c| {
                    (c.wt_len as usize) == rows.len()
                        && c.wt_loop == -1
                        && rows.iter().enumerate().all(|(i, &(w, n))| c.wt_wave[i] == w && c.wt_note[i] == n)
                })
            };

            // 1. Membran- / Pauken-Pitch-Drops (ohne Loop)
            assert!(has_wt(&[(0x81, 0xA4), (0x11, 12), (0x11, 5), (0x11, 0)]), "ms={ms}: missing timpani noise+drop");
            assert!(has_wt(&[(0x11, 12), (0x11, 7), (0x11, 3), (0x11, 0)]), "ms={ms}: missing tri pitch-drop");
            assert!(has_wt(&[(0x81, 0x9C), (0x21, 7), (0x11, 0)]), "ms={ms}: missing saw/tri drum drop");
            assert!(has_wt(&[(0x11, 5), (0x11, 2), (0x11, 0)]), "ms={ms}: missing soft membrane drop");

            // 2. Oktav- & Orgel-Fußlagen (+12, +19, +24) + Percussive-Organ-Attack
            assert!(has_wt(&[(0x11, 0x0C)]), "ms={ms}: missing +12 organ/octave sustain");
            assert!(has_wt(&[(0x11, 0x18)]), "ms={ms}: missing +24 organ/piccolo sustain");
            assert!(has_wt(&[(0x11, 0x13)]), "ms={ms}: missing +19 nazard sustain");
            assert!(has_wt(&[(0x41, 0x13), (d3, 0x80), (0x11, 0x00)]), "ms={ms}: missing 2-2/3' percussive organ attack");

            // 3. RingMod-Glocken & Bell-Pluck
            assert!(has_wt(&[(0x15, 0x00)]), "ms={ms}: missing 0x15 ringmod bell");
            assert!(has_wt(&[(0x15, 0x0C), (d3, 0x80), (0x11, 0x0C)]), "ms={ms}: missing +12 ringmod->tri bell");
            assert!(has_wt(&[(0x15, 0x18), (d3, 0x80), (0x11, 0x00)]), "ms={ms}: missing +24 ringmod->0 bell pluck");

            // 4. Reines Sustain-Noise (immer aktiv, auch wenn seed nicht 0x81)
            assert!(has_wt(&[(0x81, 0xC8)]), "ms={ms}: missing pure sustain noise 0xC8");
            assert!(has_wt(&[(0x81, 0xA8)]), "ms={ms}: missing pure sustain noise 0xA8");

            // 5. Combo-1V-Hybrid-Morph (per 0xF6 SETSR)
            assert!(has_wt(&[(0x41, 0x00), (d5, 0x80), (0xF6, 0xC8), (0x11, 0x00)]), "ms={ms}: missing combo hybrid morph 1");
            assert!(has_wt(&[(0x21, 0x0C), (d4, 0x80), (0xF6, 0xB8), (0x41, 0x00)]), "ms={ms}: missing combo hybrid morph 2");

            // 6. Slow-Swell / Reverse-Hüllkurve (0xB0, 0xF2)
            assert!(
                cands.iter().any(|c| c.ad == 0xB0 && c.sr == 0xF2),
                "ms={ms}: missing slow-swell envelope (0xB0, 0xF2)"
            );
            assert!(
                cands.iter().any(|c| c.wt_len == 1 && c.wt_wave[0] == 0x81 && c.wt_note[0] == 0xC8 && c.ad == 0xB0 && c.sr == 0xF2),
                "ms={ms}: missing reverse-cymbal noise + slow-swell combination"
            );
        }
    }

    #[test]
    fn test_discover_score_batch_and_drum_batch_invariants() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let sr = 24_000u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // Build 2 realistic target signatures (melodic bell + noise burst)
        let mut g_bell = SidGenome {
            ad: 0x07,
            sr: 0x4A,
            wt_len: 2,
            ..SidGenome::default()
        };
        g_bell.wt_wave[..2].copy_from_slice(&[0x15, 0x11]);
        g_bell.wt_note[..2].copy_from_slice(&[0x0C, 0x00]);
        let (w_bell, p_bell) = renderer.synthesize_genome(&g_bell, crate::sid_model::SynthNoteParams::new(60, 0.45, 1.0, 1), None, true);
        let f_bell = compute_audio_features(&w_bell, sr, 60, Some(0.45), p_bell);

        let mut g_noise = SidGenome {
            ad: 0x06,
            sr: 0x26,
            wt_len: 1,
            ..SidGenome::default()
        };
        g_noise.wt_wave[0] = 0x81;
        g_noise.wt_note[0] = 0xC0;
        let (w_noise, p_noise) = renderer.synthesize_genome(&g_noise, crate::sid_model::SynthNoteParams::new(48, 0.14, 1.0, 1), None, true);
        let f_noise = compute_audio_features(&w_noise, sr, 48, Some(0.14), p_noise);

        let bell_sig = crate::autotune::pack_erb_sig444(&f_bell);
        let noise_sig = crate::autotune::pack_erb_sig444(&f_noise);
        let mut mel_sigs = Vec::with_capacity(888);
        mel_sigs.extend_from_slice(&bell_sig);
        mel_sigs.extend_from_slice(&noise_sig);

        let has_noise_wave = |g: &SidGenome| -> bool {
            let n = (g.wt_len as usize).min(16);
            (0..n).any(|i| g.wt_wave[i] < 0xF0 && (g.wt_wave[i] & 0x80) != 0)
        };

        for &ms in &[1i32, 4i32] {
            let mel_hits = crate::autotune::discover_score_batch(
                crate::autotune::DiscoverBatchConfig {
                    seed_base: 0x1234_5678,
                    batch_count: 64,
                    anchor_pitch: 60,
                    is_drum: false,
                    gate_sec: 0.45,
                    total_sec: 0.75,
                    sr,
                    is_6581: false,
                    multispeed: ms,
                },
                crate::autotune::DiscoverTargets {
                    sigs_444: &mel_sigs,
                    num_targets: 2,
                    score_threshold: 100.0,
                    max_hits: 16,
                },
            );
            assert!(!mel_hits.is_empty() && mel_hits.len() <= 16, "ms={ms}: unexpected mel_hits len {}", mel_hits.len());
            assert!(
                mel_hits.windows(2).all(|w| w[0].score <= w[1].score),
                "ms={ms}: mel_hits must be sorted ascending by score"
            );
            for h in &mel_hits {
                assert!(h.target_idx < 2, "ms={ms}: target_idx {} out of bounds", h.target_idx);
                assert!(h.score.is_finite() && h.score >= 0.0);
                assert!(h.genome.wt_len >= 1 && h.genome.wt_len <= 16);
                if h.genome.wt_loop >= 0 {
                    assert!((h.genome.wt_loop as u8) < h.genome.wt_len);
                }
            }

            // Bell target must rank pitched/tonal candidates ahead of pure noise, while drum target favors noise
            let bell_only = crate::autotune::discover_score_batch(
                crate::autotune::DiscoverBatchConfig {
                    seed_base: 0x1234_5678,
                    batch_count: 64,
                    anchor_pitch: 60,
                    is_drum: false,
                    gate_sec: 0.45,
                    total_sec: 0.75,
                    sr,
                    is_6581: false,
                    multispeed: ms,
                },
                crate::autotune::DiscoverTargets {
                    sigs_444: &bell_sig,
                    num_targets: 1,
                    score_threshold: 100.0,
                    max_hits: 16,
                },
            );
            assert!(!bell_only.is_empty());
            assert!(
                !has_noise_wave(&bell_only[0].genome),
                "ms={ms}: bell target top hit should be pitched rather than noise (wt={:02X?})",
                &bell_only[0].genome.wt_wave[..bell_only[0].genome.wt_len as usize]
            );

            let drum_hits = crate::autotune::discover_drum_score_batch(
                crate::autotune::DiscoverBatchConfig {
                    seed_base: 0x8765_4321,
                    batch_count: 72,
                    anchor_pitch: 60,
                    is_drum: true,
                    gate_sec: 0.25,
                    total_sec: 0.75,
                    sr,
                    is_6581: false,
                    multispeed: ms,
                },
                crate::autotune::DiscoverTargets {
                    sigs_444: &noise_sig,
                    num_targets: 1,
                    score_threshold: 100.0,
                    max_hits: 16,
                },
            );
            assert!(!drum_hits.is_empty() && drum_hits.len() <= 16, "ms={ms}: unexpected drum_hits len {}", drum_hits.len());
            assert!(
                drum_hits.windows(2).all(|w| w[0].score <= w[1].score),
                "ms={ms}: drum_hits must be sorted ascending by score"
            );
            for h in &drum_hits {
                assert_eq!(h.target_idx, 0);
                assert!(h.score.is_finite() && h.score >= 0.0);
                assert!(h.genome.wt_len >= 1 && h.genome.wt_len <= 16);
                if h.genome.wt_loop >= 0 {
                    assert!((h.genome.wt_loop as u8) < h.genome.wt_len);
                }
            }
            assert!(
                drum_hits.iter().take(3).any(|h| has_noise_wave(&h.genome)),
                "ms={ms}: noise drum target should rank a noise candidate in top 3"
            );
        }
    }

    #[test]
    fn test_stage5b_wt_non_octave_blip_midnote_test_and_cross_sid_range() {
        use crate::loss::compute_genome_pitch_penalty;
        // Build a real smooth tonal harmonic reference (440 Hz A4 with H1..H4, 0.50 s gate)
        let sr = 48_000u32;
        let n = (sr as f64 * 0.75) as usize;
        let mut ref_wav = vec![0.0f32; n];
        for (i, s) in ref_wav.iter_mut().enumerate() {
            let t = i as f64 / sr as f64;
            let env = if t < 0.015 { t / 0.015 } else if t < 0.50 { 1.0 } else { (1.0 - (t - 0.50) / 0.25).max(0.0) };
            let w = 2.0 * std::f64::consts::PI * 440.0 * t;
            let sig = w.sin() + 0.50 * (2.0 * w).sin() + 0.30 * (3.0 * w).sin() + 0.20 * (4.0 * w).sin();
            *s = (sig * 0.45 * env) as f32;
        }
        let smooth_ref = compute_audio_features(&ref_wav, sr, 69, Some(0.50), 1.0);
        assert!(
            smooth_ref.tonal_strength >= 0.55 && smooth_ref.early_pitch_dev_st <= 0.55,
            "unexpected smooth_ref features: tonal_strength={}, early_pitch_dev_st={}",
            smooth_ref.tonal_strength,
            smooth_ref.early_pitch_dev_st
        );

        // 1. +2st 1-frame non-octave WT blip (11:00 -> 11:02 -> 11:00) must be penalized
        let mut g_blip = SidGenome {
            wt_len: 3,
            ..SidGenome::default()
        };
        g_blip.wt_wave[0] = 0x11; g_blip.wt_note[0] = 0x00;
        g_blip.wt_wave[1] = 0x11; g_blip.wt_note[1] = 0x02;
        g_blip.wt_wave[2] = 0x11; g_blip.wt_note[2] = 0x00;
        let p_blip = compute_genome_pitch_penalty(&smooth_ref, &g_blip);
        assert!(p_blip > 0.15, "Expected +2st WT blip penalty > 0.15, got {p_blip:.4}");

        // 2. GT2 wait row (0x09 <= 0x0F) is NOT a TEST-bit reset and must stay 0.0
        let mut g_wait = SidGenome {
            wt_len: 3,
            ..SidGenome::default()
        };
        g_wait.wt_wave[0] = 0x11; g_wait.wt_note[0] = 0x00;
        g_wait.wt_wave[1] = 0x09; g_wait.wt_note[1] = 0x80;
        g_wait.wt_wave[2] = 0x11; g_wait.wt_note[2] = 0x00;
        let p_wait = compute_genome_pitch_penalty(&smooth_ref, &g_wait);
        assert!(p_wait.abs() < 1e-6, "GT2 wait row 0x09 must not trigger TEST-bit penalty, got {p_wait:.4}");

        // 3. Genuine mid-note TEST-bit reset (0x19: wb > 0x0F && (wb & 0x08) != 0) must be penalized
        let mut g_test = SidGenome {
            wt_len: 3,
            ..SidGenome::default()
        };
        g_test.wt_wave[0] = 0x11; g_test.wt_note[0] = 0x00;
        g_test.wt_wave[1] = 0x19; g_test.wt_note[1] = 0x00;
        g_test.wt_wave[2] = 0x11; g_test.wt_note[2] = 0x00;
        let p_test = compute_genome_pitch_penalty(&smooth_ref, &g_test);
        assert!(p_test > 0.15, "Expected mid-note TEST-bit 0x19 penalty > 0.15, got {p_test:.4}");

        // 4. Octave chiff (+12st) must stay 0.0
        let mut g_oct = SidGenome {
            wt_len: 2,
            ..SidGenome::default()
        };
        g_oct.wt_wave[0] = 0x11; g_oct.wt_note[0] = 0x0C;
        g_oct.wt_wave[1] = 0x11; g_oct.wt_note[1] = 0x00;
        let p_oct = compute_genome_pitch_penalty(&smooth_ref, &g_oct);
        assert!(p_oct.abs() < 1e-6, "Octave chiff (+12st) must not be penalized, got {p_oct:.4}");

        // 5. B4: Cross-SID GT2 hardware pitch range guard [12..107]
        let g_plain = SidGenome::default();
        assert!(!crate::autotune::layer_pitch_in_gt2_range(30, 42, -2400.0, &g_plain));
        assert!(!crate::autotune::layer_pitch_in_gt2_range(30, 42, -3600.0, &g_plain));
        assert!(crate::autotune::layer_pitch_in_gt2_range(30, 42, -1200.0, &g_plain));
        assert!(!crate::autotune::layer_pitch_in_gt2_range(84, 96, 2400.0, &g_plain));
        assert!(crate::autotune::layer_pitch_in_gt2_range(84, 96, 0.0, &g_plain));

        // 6. B3 FFI exact-duration rendering (> 0.59 s dynamic drum tail)
        let mut g_crash = SidGenome {
            ad: 0x04,
            sr: 0xFC, // long release tail (~3s)
            wt_len: 1,
            ..SidGenome::default()
        };
        g_crash.wt_wave[0] = 0x81;
        g_crash.wt_note[0] = 0xDF;
        let f_none = FilterSpec::default();
        let sr_d = 22_050u32;
        let total_sec = 1.20f32;
        let cap = (total_sec * sr_d as f32).ceil() as usize + 1024;
        let mut out_1v = vec![0.0f32; cap];
        let mut ep_1v = 0.0f32;
        let n_1v = unsafe {
            chipforge_synth_genome_exact(
                &g_crash, &f_none, 49, 0.14, total_sec, 1.0, 1, sr_d, 0, 4, 1, 0,
                out_1v.as_mut_ptr(), out_1v.len(), &mut ep_1v,
            )
        };
        assert!(n_1v >= (1.15 * sr_d as f32) as usize, "chipforge_synth_genome_exact truncated at {n_1v}");
        let tail_rms_1v: f32 = (out_1v[(0.70 * sr_d as f32) as usize..n_1v].iter().map(|v| v * v).sum::<f32>()
            / (n_1v - (0.70 * sr_d as f32) as usize).max(1) as f32).sqrt();
        assert!(tail_rms_1v > 1e-3, "Expected audible crash tail after 0.70s in exact 1v render, got {tail_rms_1v}");

        let gs = [g_crash, g_crash];
        let fs = [f_none, f_none];
        let dets = [0.0f32, 0.0f32];
        let vols = [15u8, 12u8];
        let mut out_2v = vec![0.0f32; cap];
        let n_2v = unsafe {
            chipforge_render_cross_sid_note_exact(
                gs.as_ptr(), fs.as_ptr(), dets.as_ptr(), vols.as_ptr(), 2,
                49, 0.14, total_sec, 1.0, sr_d, 0, 4, 1,
                out_2v.as_mut_ptr(), out_2v.len(),
            )
        };
        assert!(n_2v >= (1.15 * sr_d as f32) as usize, "chipforge_render_cross_sid_note_exact truncated at {n_2v}");
        let tail_rms_2v: f32 = (out_2v[(0.70 * sr_d as f32) as usize..n_2v].iter().map(|v| v * v).sum::<f32>()
            / (n_2v - (0.70 * sr_d as f32) as usize).max(1) as f32).sqrt();
        assert!(tail_rms_2v > 1e-3, "Expected audible crash tail after 0.70s in exact 2v render, got {tail_rms_2v}");
    }

    #[test]
    fn test_sf2_probe_ffi_rejects_invalid_non_zero_pointers() {
        let mut out = [0.0f32; 256];
        let unaligned_i32 = std::ptr::without_provenance::<i32>(1);
        let unaligned_layer = std::ptr::without_provenance::<crate::sf2_synth::Sf2MixLayer>(1);

        let n_null_probe = unsafe {
            chipforge_render_sf2_probe(
                std::ptr::null(),
                std::ptr::null(),
                1,
                60,
                0.05,
                0.08,
                8000,
                0,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n_null_probe, 0);

        let n_unaligned_vel = unsafe {
            chipforge_render_sf2_probe_vel(
                std::ptr::null(),
                unaligned_i32,
                1,
                60,
                0.05,
                0.08,
                8000,
                0,
                96,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n_unaligned_vel, 0);

        let n_null_combo = unsafe {
            chipforge_render_sf2_combo_probe(
                std::ptr::null(),
                std::ptr::null(),
                1,
                60,
                0.05,
                0.08,
                8000,
                96,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n_null_combo, 0);

        let n_unaligned_combo = unsafe {
            chipforge_render_sf2_combo_probe(
                std::ptr::null(),
                unaligned_layer,
                1,
                60,
                0.05,
                0.08,
                8000,
                96,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n_unaligned_combo, 0);

        // Zero count with null pointer stays valid
        let n_zero_count = unsafe {
            chipforge_render_sf2_probe(
                std::ptr::null(),
                std::ptr::null(),
                0,
                60,
                0.02,
                0.03,
                8000,
                0,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert!(n_zero_count > 0);
    }

    #[test]
    fn test_48k_polish_accepts_zero_loss_and_respects_multispeed() {
        let sr = 48_000u32;
        let multispeed = 4i32;
        let renderer = FastGt2SidRenderer::new(sr, false, multispeed);
        let mut seed_g = SidGenome {
            ad: 0x09,
            sr: 0xA8,
            wt_len: 1,
            ..SidGenome::default()
        };
        seed_g.wt_wave[0] = 0x41;
        seed_g.wt_note[0] = 0x00;

        let opts = SearchOptions {
            enable_48k_polish: 1,
            enable_coord_polish: 0,
            ..SearchOptions::default()
        };
        let aa_decim = opts.enable_aa_decimation != 0;

        let (ref_wav, ref_ep, ref_rp) = renderer.synthesize_genome_with_len_exact_ex_with_peak(
            &seed_g, 60, 0.25, 1.0, 1, None, true, aa_decim, None, None,
        );
        let samples = [NoteSample {
            midi_pitch: 60,
            gate_sec: 0.25,
            velocity_dyn: 1.0,
        }];
        let trimmed_refs = [(ref_wav.as_slice(), 0.25f64)];
        let ref_feats = vec![crate::loss::compute_audio_features_with_peak(
            &ref_wav,
            sr,
            60,
            Some(0.25),
            ref_ep,
            Some(ref_rp),
            0,
        )];

        let (init_l, best_l, _best_g) = crate::autotune::optimize_instrument_sa_with_48k_polish(
            &trimmed_refs,
            &samples,
            &ref_feats,
            &seed_g,
            None,
            4,
            12345,
            1,
            sr,
            false,
            multispeed,
            0.0,
            &opts,
        );
        assert!(init_l.is_finite() && init_l < 1e-4, "expected ~0.0 self loss, got {init_l}");
        assert!(best_l.is_finite() && best_l < 1e-4, "expected ~0.0 best loss (not INF), got {best_l}");
    }

    #[test]
    fn test_ffi_greenfield_discover_and_nn_seed_roundtrips() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let sr = 24_000_u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        // 1. chipforge_load_neural_seed_model null/missing path guard
        unsafe {
            assert_eq!(chipforge_load_neural_seed_model(std::ptr::null(), 8), -1);
            let bad = std::ffi::CString::new("missing_cfnn_model_12345.cfnn").unwrap();
            assert_eq!(chipforge_load_neural_seed_model(bad.as_ptr(), 8), -1);
        }

        // 2. chipforge_extract_ref_erb_sig positive roundtrip
        let mut g1 = SidGenome {
            ad: 0x08,
            sr: 0xF0,
            firstwave: 0x09,
            wt_len: 1,
            ..Default::default()
        };
        g1.wt_wave[0] = 0x21;
        let (wav, _ep) = renderer.synthesize_genome_with_len_exact_ex(
            &g1, 60, 0.25, 1.0, 1, None, true, false, None, Some(0.38),
        );
        let mut sig = [0.0_f32; 444];
        let rc_sig = unsafe {
            chipforge_extract_ref_erb_sig(
                wav.as_ptr(),
                wav.len() as i32,
                sr,
                60,
                0.25,
                sig.as_mut_ptr(),
            )
        };
        assert_eq!(rc_sig, 0);
        assert!(sig.iter().all(|v| v.is_finite()));
        assert!(sig.iter().any(|&v| v > 0.0));

        // 3. chipforge_discover_score_batch positive roundtrip
        let mut hits = vec![
            NativeDiscoverHit {
                target_idx: 0,
                score: 0.0,
                patch_hash: 0,
                genome: SidGenome::default(),
                filter: FilterSpec::default(),
                is_ringmod_or_sync: 0,
            };
            4
        ];
        let n_mel = unsafe {
            chipforge_discover_score_batch(
                100,
                12,
                60,
                0.25,
                0.38,
                sr,
                0,
                1,
                sig.as_ptr(),
                1,
                500.0,
                hits.as_mut_ptr(),
                hits.len() as i32,
            )
        };
        assert!(n_mel >= 0, "discover_score_batch failed: {n_mel}");
        for h in &hits[..(n_mel as usize)] {
            assert_eq!(h.target_idx, 0);
            assert!(h.score.is_finite() && h.score <= 500.0);
        }

        // 4. chipforge_discover_drum_score_batch invalid guard + positive roundtrip
        unsafe {
            assert_eq!(
                chipforge_discover_drum_score_batch(
                    1, 12, 0, 0, 1, sig.as_ptr(), 1, 100.0, hits.as_mut_ptr(), 4
                ),
                -1
            );
            assert_eq!(
                chipforge_discover_drum_score_batch(
                    1, 12, sr, 0, 1, std::ptr::null(), 1, 100.0, hits.as_mut_ptr(), 4
                ),
                -1
            );
        }
        let n_drum = unsafe {
            chipforge_discover_drum_score_batch(
                200,
                12,
                sr,
                0,
                1,
                sig.as_ptr(),
                1,
                500.0,
                hits.as_mut_ptr(),
                hits.len() as i32,
            )
        };
        assert!(n_drum >= 0, "discover_drum_score_batch failed: {n_drum}");

        // 5. chipforge_discover_greenfield_2v3v_batch invalid guard + positive roundtrip
        let mut g2 = g1;
        g2.wt_wave[0] = 0x41;
        g2.pt_init = 0x0580;
        let seed_gs = [g1, g2];
        let seed_fs = [FilterSpec::default(), FilterSpec::default()];
        let mut multi_hits = vec![
            autotune::DiscoverMultiHit {
                target_idx: 0,
                voices: 0,
                vol2: 0,
                vol3: 0,
                _pad: 0,
                score: 0.0,
                combo_hash: 0,
                g1: SidGenome::default(),
                f1: FilterSpec::default(),
                g2: SidGenome::default(),
                f2: FilterSpec::default(),
                g3: SidGenome::default(),
                f3: FilterSpec::default(),
            };
            4
        ];
        unsafe {
            assert_eq!(
                chipforge_discover_greenfield_2v3v_batch(
                    seed_gs.as_ptr(),
                    seed_fs.as_ptr(),
                    2,
                    60,
                    0,
                    0.25,
                    0.38,
                    0,
                    0,
                    1,
                    sig.as_ptr(),
                    1,
                    100.0,
                    multi_hits.as_mut_ptr(),
                    4,
                ),
                -1
            );
        }
        let n_multi = unsafe {
            chipforge_discover_greenfield_2v3v_batch(
                seed_gs.as_ptr(),
                seed_fs.as_ptr(),
                2,
                60,
                0,
                0.25,
                0.38,
                sr,
                0,
                1,
                sig.as_ptr(),
                1,
                100.0,
                multi_hits.as_mut_ptr(),
                multi_hits.len() as i32,
            )
        };
        assert!(n_multi > 0, "expected >= 1 greenfield multi hit, got {n_multi}");
        for h in &multi_hits[..(n_multi as usize)] {
            assert_eq!(h.target_idx, 0);
            assert!(h.voices == 2 || h.voices == 3);
            assert!((1..=15).contains(&h.vol2));
            assert!(h.score.is_finite());
        }
    }

    #[test]
    fn test_ffi_drum_all_tiers_and_autotune_batch_exports() {
        let _gpu_guard = crate::cuda_backend::gpu_test_read_lock();
        let sr = 22_050_u32;
        let renderer = FastGt2SidRenderer::new(sr, false, 1);

        let mut g_seed = SidGenome {
            ad: 0x06,
            sr: 0x86,
            firstwave: 0x09,
            wt_len: 2,
            ..Default::default()
        };
        g_seed.wt_wave[0] = 0x81;
        g_seed.wt_note[0] = 0xD0;
        g_seed.wt_wave[1] = 0x11;
        g_seed.wt_note[1] = 0x94;

        // 1. chipforge_optimize_drum_all_tiers_ex
        let (mut drum_ref, _) = renderer.synthesize_genome_with_len_ex(
            &g_seed, 38, 0.14, 1.0, 1, None, true, false, Some(0.24),
        );
        drum_ref.truncate((0.24 * sr as f64) as usize);
        let mut dry_g = SidGenome::default();
        let mut dry_loss = f32::NAN;
        let mut r2 = Drum2SidResult::default();
        let mut r_sc = Drum2SidResult::default();
        let mut r_sc3 = crate::drums::Drum3SidResult::default();
        let mut r3 = crate::drums::Drum3SidResult::default();
        unsafe {
            assert_eq!(
                chipforge_optimize_drum_all_tiers_ex(
                    std::ptr::null(),
                    100,
                    0.14,
                    38,
                    sr,
                    0,
                    1,
                    2,
                    1,
                    1,
                    1,
                    1,
                    &g_seed,
                    &mut dry_g,
                    &mut dry_loss,
                    &mut r2,
                    &mut r_sc,
                    &mut r_sc3,
                    &mut r3,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_drum_all_tiers_ex(
                    drum_ref.as_ptr(),
                    drum_ref.len(),
                    0.14,
                    38,
                    sr,
                    0,
                    1,
                    2,
                    0x1234,
                    1,
                    1,
                    1,
                    &g_seed,
                    &mut dry_g,
                    &mut dry_loss,
                    &mut r2,
                    &mut r_sc,
                    &mut r_sc3,
                    &mut r3,
                ),
                0
            );
        }
        assert!(dry_loss.is_finite() && dry_loss >= 0.0);
        assert!(
            r2.loss_2sid.is_finite()
                && r_sc.loss_2sid.is_finite()
                && r_sc3.loss_3sid.is_finite()
                && r3.loss_3sid.is_finite()
        );

        // 2. chipforge_apply_filter_keytrack
        unsafe {
            assert_eq!(
                chipforge_apply_filter_keytrack(0x50, 72, 0x45, 0),
                crate::sid_model::apply_filter_keytrack(0x50, 72, 0x45, false)
            );
            assert_eq!(
                chipforge_apply_filter_keytrack(0x50, 48, 0x45, 1),
                crate::sid_model::apply_filter_keytrack(0x50, 48, 0x45, true)
            );
        }

        // 3. Melodic autotune FFI exports
        let mut g_mel = SidGenome {
            ad: 0x08,
            sr: 0xF0,
            firstwave: 0x09,
            wt_len: 1,
            ..Default::default()
        };
        g_mel.wt_wave[0] = 0x21;
        let mut g_mel2 = g_mel;
        g_mel2.wt_wave[0] = 0x41;
        g_mel2.pt_init = 0x0600;

        let sample = NoteSample {
            midi_pitch: 60,
            gate_sec: 0.22,
            velocity_dyn: 1.0,
        };
        let (mel_wav, _) = renderer.synthesize_genome_with_len_exact_ex(
            &g_mel, 60, 0.22, 1.0, 1, None, true, false, None, Some(0.32),
        );
        let wav_ptrs = [mel_wav.as_ptr()];
        let wav_lens = [mel_wav.len()];
        let samples = [sample];
        let mut opts = SearchOptions {
            enable_aa_decimation: 0,
            enable_48k_polish: 0,
            enable_coord_polish: 0,
            enable_greenfield: 0,
            max_inner_threads: 1,
            ..Default::default()
        };

        // 3a. chipforge_eval_filter_grid
        let filts = [
            FilterSpec::default(),
            FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: 0x70,
                filt_res: 0x03,
                filt_voice_mask: 0x01,
                ..Default::default()
            },
        ];
        let mut grid_losses = [f32::NAN; 2];
        unsafe {
            assert_eq!(
                chipforge_eval_filter_grid(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    &g_mel,
                    3, // invalid num_genomes != 1 && != num_samples
                    filts.as_ptr(),
                    2,
                    sr,
                    0,
                    1,
                    1,
                    0.5,
                    grid_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_filter_grid(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    &g_mel,
                    1,
                    filts.as_ptr(),
                    2,
                    sr,
                    0,
                    1,
                    1,
                    0.5,
                    grid_losses.as_mut_ptr(),
                ),
                0
            );
        }
        assert!(grid_losses[0].is_finite() && grid_losses[0] < 0.05);
        assert!(grid_losses[1].is_finite());

        // 3b. chipforge_eval_cross_matrix_batch_ex
        let t_counts = [1usize];
        let t_bright = [0.5f32];
        let tier_lc = [1u8, 2u8];
        let tier_gs = [
            g_mel,
            SidGenome::default(),
            SidGenome::default(),
            g_mel,
            g_mel2,
            SidGenome::default(),
        ];
        let tier_fs = [FilterSpec::default(); 6];
        let tier_det = [0.0f32; 6];
        let tier_vols = [15u8, 15, 15, 12, 8, 15];
        let tier_vms = [1i32, 1i32];
        let mut mat_losses = [f32::NAN; 2];
        unsafe {
            assert_eq!(
                chipforge_eval_cross_matrix_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    t_counts.as_ptr(),
                    t_bright.as_ptr(),
                    0,
                    tier_lc.as_ptr(),
                    tier_gs.as_ptr(),
                    tier_fs.as_ptr(),
                    tier_det.as_ptr(),
                    tier_vols.as_ptr(),
                    tier_vms.as_ptr(),
                    2,
                    sr,
                    0,
                    1,
                    0,
                    1,
                    mat_losses.as_mut_ptr(),
                ),
                -1
            );
            assert_eq!(
                chipforge_eval_cross_matrix_batch_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    t_counts.as_ptr(),
                    t_bright.as_ptr(),
                    1,
                    tier_lc.as_ptr(),
                    tier_gs.as_ptr(),
                    tier_fs.as_ptr(),
                    tier_det.as_ptr(),
                    tier_vols.as_ptr(),
                    tier_vms.as_ptr(),
                    2,
                    sr,
                    0,
                    1,
                    0,
                    1,
                    mat_losses.as_mut_ptr(),
                ),
                0
            );
        }
        assert!(mat_losses.iter().all(|v| v.is_finite() && *v >= 0.0));
        assert!(mat_losses[0] < 0.05);

        // 3c. chipforge_optimize_instrument_multi_seed_ex
        let seeds = [g_mel, g_mel2];
        let mut out_g = SidGenome::default();
        let mut init_l = f32::NAN;
        let mut best_l = f32::NAN;
        let mut c2_g = SidGenome::default();
        let mut c2_l = f32::NAN;
        let mut c4_g = SidGenome::default();
        let mut c4_l = f32::NAN;
        unsafe {
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    seeds.as_ptr(),
                    0,
                    std::ptr::null(),
                    4,
                    7,
                    1,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut out_g,
                    &mut init_l,
                    &mut best_l,
                    &mut c2_g,
                    &mut c2_l,
                    &mut c4_g,
                    &mut c4_l,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_instrument_multi_seed_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    seeds.as_ptr(),
                    2,
                    std::ptr::null(),
                    4,
                    7,
                    1,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut out_g,
                    &mut init_l,
                    &mut best_l,
                    &mut c2_g,
                    &mut c2_l,
                    &mut c4_g,
                    &mut c4_l,
                ),
                0
            );
        }
        assert!(init_l.is_finite() && best_l.is_finite() && c2_l.is_finite() && c4_l.is_finite());
        assert!(best_l <= init_l + 1e-6);

        // 3d. chipforge_refine_instrument_variants_ex
        opts.skip_coarse_sweep = 1;
        let mut var_res = InstrumentVariantsResult::default();
        unsafe {
            assert_eq!(
                chipforge_refine_instrument_variants_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    std::ptr::null(),
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut var_res,
                ),
                -1
            );
            assert_eq!(
                chipforge_refine_instrument_variants_ex(
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    &g_mel,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut var_res,
                ),
                0
            );
        }
        assert!(var_res.dry_1v_loss.is_finite());

        // 3e. chipforge_refine_cross_sid_mod_variants_ex & chipforge_optimize_melodic_same_chip_ex
        let in_cross = CrossSidVariantsResult {
            has_cross_2v: 1,
            cross_2v_loss: 0.25,
            cross_2v_genomes: [g_mel, g_mel2],
            cross_2v_filters: [FilterSpec::default(), FilterSpec::default()],
            cross_2v_layer_vol: [15, 10],
            ..Default::default()
        };
        let rm_f = FilterSpec::default();
        let mut out_mod_cross = CrossSidVariantsResult::default();
        let mut out_sc_cross = CrossSidVariantsResult::default();
        unsafe {
            assert_eq!(
                chipforge_refine_cross_sid_mod_variants_ex(
                    std::ptr::null(),
                    0.1,
                    &g_mel2,
                    &rm_f,
                    0.2,
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut out_mod_cross,
                ),
                -1
            );
            assert_eq!(
                chipforge_refine_cross_sid_mod_variants_ex(
                    &in_cross,
                    0.1,
                    &g_mel2,
                    &rm_f,
                    0.2,
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut out_mod_cross,
                ),
                0
            );
            assert_eq!(
                chipforge_optimize_melodic_same_chip_ex(
                    std::ptr::null(),
                    0.1,
                    0,
                    std::ptr::null(),
                    std::ptr::null(),
                    0.0,
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut out_sc_cross,
                ),
                -1
            );
            assert_eq!(
                chipforge_optimize_melodic_same_chip_ex(
                    &in_cross,
                    0.1,
                    1,
                    &g_mel2,
                    &rm_f,
                    0.2,
                    wav_ptrs.as_ptr(),
                    wav_lens.as_ptr(),
                    samples.as_ptr(),
                    1,
                    sr,
                    0,
                    1,
                    0.5,
                    &opts,
                    &mut out_sc_cross,
                ),
                0
            );
        }
        assert!(out_mod_cross.cross_2v_loss.is_finite());
        assert!(out_sc_cross.cross_2v_loss.is_finite());
    }

    #[test]
    fn test_ffi_worker_progress_and_sf2_metadata_guards() {
        // Worker slot + progress + detail + hint
        chipforge_set_active_workers_hint(2);
        chipforge_set_worker_slot(0);
        let sub = chipforge_get_worker_subprogress(0);
        let _ = sub; // packed u64, must not panic
        let mut step_temp = 0u64;
        let mut top_losses = [0.0f32; 8];
        let cnt = unsafe { chipforge_get_worker_detail(0, &mut step_temp, top_losses.as_mut_ptr(), 8) };
        assert!((0..=8).contains(&cnt));
        assert_eq!(
            unsafe { chipforge_get_worker_detail(-1, std::ptr::null_mut(), std::ptr::null_mut(), 0) },
            0
        );
        chipforge_set_worker_slot(-1);

        // SF2 metadata FFI null & missing-file guards (no external .sf2 needed)
        unsafe {
            assert_eq!(chipforge_get_sf2_drum_note_hash(std::ptr::null(), 0, 36), 0);
            let bad_sf2 = std::ffi::CString::new("nonexistent_sf2_for_test.sf2").unwrap();
            assert_eq!(chipforge_get_sf2_drum_note_hash(bad_sf2.as_ptr(), 0, 36), 0);

            let mut min_k = -1i32;
            let mut max_k = -1i32;
            assert_eq!(
                chipforge_get_sf2_program_keyrange(std::ptr::null(), 0, &mut min_k, &mut max_k),
                0
            );
            assert_eq!(
                chipforge_get_sf2_program_keyrange(bad_sf2.as_ptr(), 0, std::ptr::null_mut(), &mut max_k),
                0
            );
            assert_eq!(
                chipforge_get_sf2_program_keyrange(bad_sf2.as_ptr(), 0, &mut min_k, &mut max_k),
                0
            );
        }
    }

    #[test]
    fn test_ffi_audio_controls_live_synth_scopes_and_sequence_play() {
        struct AudioCleanup;
        impl Drop for AudioCleanup {
            fn drop(&mut self) {
                chipforge_audio_live_all_notes_off();
                chipforge_audio_stop();
            }
        }
        let _guard = audio_player::AudioTestGuard::new(false);
        let _cleanup = AudioCleanup;

        // 1. PCM load + loop/speed/play/pause/status + scope getters
        chipforge_audio_set_vice_stereo(1);
        let sr = 44_100_u32;
        let frames = 4096_usize;
        let mut stereo_pcm = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let v = 0.35 * (std::f32::consts::TAU * 440.0 * (i as f32) / (sr as f32)).sin();
            stereo_pcm.push(v);
            stereo_pcm.push(v);
        }
        assert_eq!(unsafe { chipforge_audio_load_stereo_pcm(std::ptr::null(), frames, sr) }, 0);
        assert_eq!(unsafe { chipforge_audio_load_stereo_pcm(stereo_pcm.as_ptr(), usize::MAX, sr) }, 0);
        let loaded = unsafe { chipforge_audio_load_stereo_pcm(stereo_pcm.as_ptr(), frames, sr) };
        assert_eq!(loaded, frames);

        chipforge_audio_set_loop(100, 2000);
        chipforge_audio_set_speed(125);
        assert_eq!(chipforge_audio_play(), 1);
        let mut pos = 0usize;
        let mut total = 0usize;
        let mut out_sr = 0u32;
        let mut playing = 0u8;
        let mut buffered = 0usize;
        let mut is_rendering = 0u8;
        unsafe {
            chipforge_audio_status(&mut pos, &mut total, &mut out_sr, &mut playing, &mut buffered, &mut is_rendering);
        }
        assert_eq!(total, frames);
        assert_eq!(buffered, frames);
        assert_eq!(is_rendering, 0);
        assert_eq!(out_sr, sr);
        assert_eq!(playing, 1);

        let mut scope = [0.0f32; 128];
        let mut bins = [0.0f32; 64];
        unsafe {
            chipforge_audio_get_scope(scope.as_mut_ptr(), scope.len(), bins.as_mut_ptr(), bins.len());
            chipforge_audio_get_scope_at(1024, scope.as_mut_ptr(), scope.len(), bins.as_mut_ptr(), bins.len());
        }
        assert!(scope.iter().any(|&v| v.abs() > 0.05));
        chipforge_audio_pause();
        unsafe {
            chipforge_audio_status(&mut pos, &mut total, &mut out_sr, &mut playing, &mut buffered, &mut is_rendering);
        }
        assert_eq!(playing, 0);

        // 2. chipforge_render_and_play_sidfont_sequence + voice/chip scope & ctrl/regs FFI
        let mut g = SidGenome {
            ad: 0x08,
            sr: 0xF0,
            firstwave: 0x09,
            wt_len: 1,
            ..Default::default()
        };
        g.wt_wave[0] = 0x21;
        let tier = crate::sid_model::SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            target_chip: 0,
            is_same_chip: 1,
            _pad: 0,
        };
        let filt = FilterSpec::default();
        let det = [0.0f32];
        let vol = [15u8];
        let note = crate::sid_model::SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 0.20,
            midi_pitch: 60,
            velocity_dyn: 1.0,
            channel: 0,
            tier_index: 0,
        };
        unsafe {
            assert_eq!(
                chipforge_render_and_play_sidfont_sequence(
                    std::ptr::null(),
                    1,
                    &g,
                    &filt,
                    det.as_ptr(),
                    vol.as_ptr(),
                    1,
                    &note,
                    1,
                    0.25,
                    0,
                    1,
                    0,
                    44_100,
                    0,
                ),
                0
            );
        }
        let seq_frames = unsafe {
            chipforge_render_and_play_sidfont_sequence(
                &tier,
                1,
                &g,
                &filt,
                det.as_ptr(),
                vol.as_ptr(),
                1,
                &note,
                1,
                0.25,
                0,
                1,
                0,
                44_100,
                1,
            )
        };
        assert!(seq_frames > 4000);
        let mut v_scope = [0.0f32; 128];
        let mut c_scope = [0.0f32; 128];
        unsafe {
            assert_eq!(chipforge_audio_get_voice_scope(0, v_scope.as_mut_ptr(), v_scope.len()), 1);
            assert_eq!(chipforge_audio_get_voice_scope_at(0, 2000, v_scope.as_mut_ptr(), v_scope.len()), 1);
            assert_eq!(chipforge_audio_get_chip_scope(0, c_scope.as_mut_ptr(), c_scope.len()), 1);
            assert_eq!(chipforge_audio_get_chip_scope_at(0, 2000, c_scope.as_mut_ptr(), c_scope.len()), 1);
            let _ = chipforge_audio_get_voice_ctrl(0);
            let _ = chipforge_audio_get_voice_ctrl_at(0, 2000);
            let mut regs = [0u8; 25];
            let _ = chipforge_audio_get_chip_regs(0, regs.as_mut_ptr(), 25);
            let _ = chipforge_audio_get_chip_regs_at(2000, 0, regs.as_mut_ptr(), 25);
        }
        assert!(v_scope.iter().any(|&v| v.abs() > 0.01));
        assert!(c_scope.iter().any(|&v| v.abs() > 0.01));

        // 3. Live synth FFI controls (null guards + normal calls)
        let live_note = audio_player::SidPreviewNote {
            start_sec: 0.0,
            dur_sec: 0.25,
            pitch: 60,
            dyn_val: 1.0,
            genome: g,
            filter: filt,
            has_filter: 0,
        };
        let inst_id = [1u16];
        let patch = crate::live_synth::SidSynthPatch {
            genome: g,
            filter: filt,
            has_filter: 0,
        };
        let st_l = [0x01u8, 0x02];
        let st_r = [0x04u8, 0x08];
        unsafe {
            chipforge_audio_live_notes_on(std::ptr::null(), inst_id.as_ptr(), 1, 60, 1.0, 0, 1, 0.25);
            chipforge_audio_live_notes_on(&live_note, inst_id.as_ptr(), 1, 60, 1.0, 0, 1, 0.25);
            chipforge_audio_live_update_params(1, std::ptr::null());
            chipforge_audio_live_update_params(1, &patch);
            chipforge_audio_live_set_speed_table(st_l.as_ptr(), st_r.as_ptr(), 2);
        }
        chipforge_audio_live_note_off(60);
        chipforge_audio_live_all_notes_off();
    }
}
