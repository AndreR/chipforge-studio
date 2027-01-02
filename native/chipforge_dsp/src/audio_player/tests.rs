use super::engine::*;
use super::scope::*;
use super::tracker_player::*;
use crate::live_synth::{LiveSidSynth, SidSynthPatch};
use crate::sid_model::{gt2_note_to_freq_word, FilterSpec, SidGenome, StatefulSidChip};
use realfft::RealFftPlanner;
use std::f32::consts::TAU;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicUsize, Ordering};
use std::sync::Arc;


    fn note(start: f32, dur: f32, ch: i32, pitch: i32) -> MidiPreviewNote {
        MidiPreviewNote { start_sec: start, dur_sec: dur, channel: ch, pitch, vel: 100, prog: 5 }
    }

    #[test]
    fn midi_preview_schedule_orders_note_off_then_controls_then_note_on_at_same_sample() {
        let notes = [note(0.0, 1.0, 3, 60), note(1.0, 1.0, 3, 62)];
        let ctrls = [
            MidiPreviewCtrl { time_sec: 1.0, channel: 3, kind: MIDI_CTRL_KIND_CC, number: 7, value: 40 },
            MidiPreviewCtrl { time_sec: 1.0, channel: 3, kind: MIDI_CTRL_KIND_PITCH_BEND, number: 0, value: 12000 },
        ];
        let ev = schedule_midi_events(&notes, &ctrls, 1000, 5000);
        let at_1s: Vec<MidiEvKind> = ev.iter().filter(|e| e.sample_idx == 1000).map(|e| e.kind).collect();
        assert_eq!(
            at_1s,
            vec![MidiEvKind::NoteOff, MidiEvKind::Control, MidiEvKind::PitchBend, MidiEvKind::NoteOn]
        );
        assert!(ev.windows(2).all(|w| w[0].sample_idx <= w[1].sample_idx));
    }

    #[test]
    fn midi_preview_schedule_clamps_controller_values_and_drops_unknown_kinds() {
        let notes = [note(0.0, 0.5, 0, 60)];
        let ctrls = [
            MidiPreviewCtrl { time_sec: 0.0, channel: 99, kind: MIDI_CTRL_KIND_CC, number: 500, value: -3 },
            MidiPreviewCtrl { time_sec: 0.1, channel: 0, kind: MIDI_CTRL_KIND_PITCH_BEND, number: 0, value: 99_999 },
            MidiPreviewCtrl { time_sec: 0.2, channel: 0, kind: 42, number: 1, value: 1 },
            MidiPreviewCtrl { time_sec: f32::NAN, channel: 0, kind: MIDI_CTRL_KIND_CC, number: 1, value: 64 },
        ];
        let ev = schedule_midi_events(&notes, &ctrls, 1000, 5000);
        let cc: Vec<_> = ev.iter().filter(|e| e.kind == MidiEvKind::Control).collect();
        assert_eq!(cc.len(), 2, "unknown controller kinds are dropped, NaN time is clamped to 0");
        assert_eq!((cc[0].channel, cc[0].pitch, cc[0].vel), (15, 127, 0));
        let pb = ev.iter().find(|e| e.kind == MidiEvKind::PitchBend).unwrap();
        assert_eq!(pb.vel, 16383);
        assert_eq!(ev.iter().filter(|e| e.kind == MidiEvKind::PitchBend).count(), 1);
    }

    #[test]
    fn midi_preview_without_soundfont_ignores_controllers_but_still_renders() {
        let notes = [note(0.0, 0.25, 0, 60)];
        let ctrls = [MidiPreviewCtrl { time_sec: 0.0, channel: 0, kind: MIDI_CTRL_KIND_CC, number: 7, value: 10 }];
        let pcm_with_ctrls = render_midi_preview_pcm(None, &notes, &ctrls, 44100);
        let pcm_no_ctrls = render_midi_preview_pcm(None, &notes, &[], 44100);
        assert!(pcm_with_ctrls.iter().any(|&v| v.abs() > 0.01));
        assert_eq!(pcm_with_ctrls, pcm_no_ctrls);
    }


    use super::AudioTestGuard;

    struct TestChipSong {
        chip_is_6581: [u8; 1],
        row_times: Vec<f64>,
        rows: Vec<NativeTrackerPreviewRow>,
        insts: Vec<NativeTrackerPreviewInst>,
        wt_l: Vec<u8>,
        wt_r: Vec<u8>,
        sr: u32,
    }

    impl TestChipSong {
        fn new(sr: u32, total_rows: usize) -> Self {
            let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.5).collect();
            let mut rows = vec![
                NativeTrackerPreviewRow {
                    note: 0,
                    inst: 0,
                    cmd: 0,
                    data: 0,
                };
                3 * total_rows
            ];
            for r in 0..total_rows {
                let ch = r % 3;
                rows[ch * total_rows + r] = NativeTrackerPreviewRow {
                    note: 0x60 + 48 + (r % 12) as u8,
                    inst: 1,
                    cmd: 0,
                    data: 0,
                };
            }
            let insts = vec![NativeTrackerPreviewInst {
                ad: 0x18,
                sr: 0xA6,
                first_wave: 0x09,
                gate_timer: 0x02,
                wt_ptr: 1,
                ..Default::default()
            }];
            Self {
                chip_is_6581: [0],
                row_times,
                rows,
                insts,
                wt_l: vec![0x21, 0xFF],
                wt_r: vec![0x00, 0x00],
                sr,
            }
        }

        fn as_native(&self) -> NativeTrackerPreviewSong {
            let total_rows = self.row_times.len() - 1;
            NativeTrackerPreviewSong {
                num_sids: 1,
                multispeed: 1,
                sample_rate: self.sr,
                muted_voice_mask: 0,
                is_ntsc: 0,
                _pad0: 0,
                chip_is_6581: self.chip_is_6581.as_ptr(),
                total_rows,
                row_times: self.row_times.as_ptr(),
                rows: self.rows.as_ptr(),
                insts: self.insts.as_ptr(),
                num_insts: self.insts.len(),
                wt_l: self.wt_l.as_ptr(),
                wt_r: self.wt_r.as_ptr(),
                wt_len: self.wt_l.len(),
                pt_l: std::ptr::null(),
                pt_r: std::ptr::null(),
                pt_len: 0,
                ft_l: std::ptr::null(),
                ft_r: std::ptr::null(),
                ft_len: 0,
                st_l: std::ptr::null(),
                st_r: std::ptr::null(),
                st_len: 0,
            }
        }
    }

    #[test]
    fn progressive_load_renders_initial_chunk_and_completes_in_background() {
        let _guard = AudioTestGuard::new(true);

        let sr = 22050_u32;
        // 6 seconds of notes (spanning 3 chunks of 2s each)
        let test_song = TestChipSong::new(sr, 12);
        let song = test_song.as_native();
        let total_frames =
            unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert!(total_frames > (sr as usize) * 5, "expected >5s song, got {total_frames}");

        let initial_buffered = crate::chipforge_audio_buffered_frames();
        assert_eq!(
            initial_buffered,
            (sr as usize) * PROGRESSIVE_CHUNK_SECONDS,
            "initial buffered_frames should be 2s"
        );
        assert!(initial_buffered < total_frames);

        // Seek past initial buffered_frames should clamp to buffered_frames while rendering
        let cur_buf = crate::chipforge_audio_buffered_frames();
        if cur_buf < total_frames {
            crate::chipforge_audio_seek(total_frames);
            let status = audio_status();
            assert_eq!(status.total_frames, total_frames);
            assert_eq!(status.sample_rate, sr);
            assert!(status.is_rendering);
            assert!(status.current_frame <= crate::chipforge_audio_buffered_frames());
        }

        // Wait for background thread to complete all chunks (generous timeout under full-suite debug contention)
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(60);
        while crate::chipforge_audio_buffered_frames() < total_frames {
            assert!(
                std::time::Instant::now() < deadline,
                "progressive background render timed out at {}/{}",
                crate::chipforge_audio_buffered_frames(),
                total_frames
            );
            std::thread::sleep(std::time::Duration::from_millis(20));
        }

        assert_eq!(crate::chipforge_audio_buffered_frames(), total_frames);

        // Seeking across full song should now work up to total_frames
        crate::chipforge_audio_seek(total_frames - 100);
        let status = audio_status();
        assert_eq!(status.current_frame, total_frames - 100);
        assert_eq!(status.buffered_frames, total_frames);
        assert!(!status.is_rendering);

        // Verify audio samples & per-voice scopes are populated across early and late chunks
        let data = PLAYER.buffer.lock().unwrap().data.clone();
        assert!(data.is_render_done());
        let mut has_early = false;
        for f in 0..(sr as usize) {
            let (l, r) = data.sample_lr(f);
            assert!(l.is_finite() && r.is_finite());
            if l.abs() > 0.01 || r.abs() > 0.01 {
                has_early = true;
            }
        }
        assert!(has_early, "first chunk should contain audible samples");

        let mut has_late = false;
        for f in (sr as usize * 4)..total_frames {
            let (l, r) = data.sample_lr(f);
            assert!(l.is_finite() && r.is_finite());
            if l.abs() > 0.01 || r.abs() > 0.01 {
                has_late = true;
            }
        }
        assert!(has_late, "late chunk should contain audible samples");

        // Verify scope helpers work on progressive buffer (seek 120ms into note 6 on voice 0)
        let _ = play_audio();
        crate::chipforge_audio_seek(sr as usize * 3 + (sr as usize / 8));
        let mut scope = [0.0_f32; 128];
        let mut bins = [0.0_f32; 16];
        get_scope_and_spectrum(&mut scope, &mut bins);
        assert!(scope.iter().any(|&v| v.abs() > 0.005));
        assert!(get_voice_scope(0, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005));
        assert!(get_chip_scope(0, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005));

        crate::chipforge_audio_stop();
    }

    #[test]
    fn stop_and_reload_cancel_background_render_cleanly() {
        let _guard = AudioTestGuard::new(true);

        let sr = 22050_u32;
        let test_song = TestChipSong::new(sr, 40);
        let song = test_song.as_native();

        let total1 =
            unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert!(total1 > (sr as usize) * 10);

        // Stop immediately cancels & joins background render thread and clears the incomplete buffer
        crate::chipforge_audio_stop();
        assert!(PLAYER.render_job.lock().unwrap().is_none());
        let data_after_stop = PLAYER.buffer.lock().unwrap().data.clone();
        assert!(data_after_stop.is_render_done());
        let st_after_stop = audio_status();
        assert_eq!(st_after_stop.total_frames, 0, "incomplete cancelled render must not report TotalFrames > 0");
        assert_eq!(st_after_stop.buffered_frames, 0);
        assert!(!st_after_stop.is_rendering);
        assert!(!play_audio(), "play_audio() must refuse to play after incomplete render was stopped");

        // Reloading immediately cancels previous background job cleanly
        let total2 =
            unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert_eq!(total2, total1);
        // Static non-progressive load cancels background job and reports buffered_frames == total_frames
        let static_pcm = vec![0.1_f32; 2000 * 2];
        let static_total = load_pcm_buffer(static_pcm, sr);
        assert_eq!(static_total, 2000);
        assert_eq!(crate::chipforge_audio_buffered_frames(), 2000);
        assert!(PLAYER.render_job.lock().unwrap().is_none());

        crate::chipforge_audio_stop();
        // Stopping a complete buffer preserves it for instant replay
        let st_after_static_stop = audio_status();
        assert_eq!(st_after_static_stop.total_frames, 2000);
        assert_eq!(st_after_static_stop.buffered_frames, 2000);
        assert!(!st_after_static_stop.is_rendering);
        assert!(play_audio());
        crate::chipforge_audio_stop();
    }

    #[test]
    fn stop_after_completed_progressive_render_preserves_buffer_while_incomplete_export_fails() {
        let _guard = AudioTestGuard::new(true);

        let sr = 22050_u32;
        let test_song = TestChipSong::new(sr, 12);
        let song = test_song.as_native();
        let total = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert!(total > (sr as usize) * 5);
        wait_for_progressive_done(total);

        crate::chipforge_audio_stop();
        let st = audio_status();
        assert_eq!(st.total_frames, total);
        assert_eq!(st.buffered_frames, total);
        assert!(!st.is_rendering);
        assert!(play_audio(), "completed progressive buffer remains playable after Stop");
        crate::chipforge_audio_stop();

        // Direct FFI status reflects incomplete non-rendering state if ever encountered,
        // and export_current_wav rejects an incomplete buffer rather than writing truncated audio.
        let prog = Arc::new(ProgressiveAudioBuffer {
            samples: (0..100 * 2).map(|_| AtomicU32::new(0)).collect(),
            voice_mono: Vec::new(),
            voice_mix_mono: Vec::new(),
            voice_ctrl: Vec::new(),
            chip_regs: Vec::new(),
            buffered_frames: AtomicUsize::new(25),
            render_done: AtomicBool::new(true),
            total_frames: 100,
            sample_rate: sr,
        });
        {
            let mut g = PLAYER.buffer.lock().unwrap();
            g.data = AudioData::Progressive(prog);
        }
        let mut out_pos = 999usize;
        let mut out_total = 0usize;
        let mut out_sr = 0u32;
        let mut out_playing = 1u8;
        let mut out_buf = 0usize;
        let mut out_rendering = 1u8;
        unsafe {
            crate::chipforge_audio_status(
                &mut out_pos,
                &mut out_total,
                &mut out_sr,
                &mut out_playing,
                &mut out_buf,
                &mut out_rendering,
            );
        }
        assert_eq!((out_total, out_buf, out_rendering), (100, 25, 0));
        assert!(!play_audio());
        let tmp = std::env::temp_dir().join("cf_issue67_incomplete_export.wav");
        let err = export_current_wav(tmp.to_str().unwrap()).expect_err("incomplete buffer must fail WAV export");
        let _ = std::fs::remove_file(&tmp);
        assert!(err.contains("cancelled"), "unexpected error: {err}");
    }

    #[test]
    fn callback_buffers_silently_without_advancing_past_buffered_frames() {
        let total_frames = 100usize;
        let mut samples = Vec::with_capacity(total_frames * 2);
        samples.resize_with(total_frames * 2, || AtomicU32::new(0));
        for f in 0..10 {
            samples[f * 2].store(0.5_f32.to_bits(), Ordering::Relaxed);
            samples[f * 2 + 1].store((-0.5_f32).to_bits(), Ordering::Relaxed);
        }
        let prog = Arc::new(ProgressiveAudioBuffer {
            samples,
            voice_mono: Vec::new(),
            voice_mix_mono: Vec::new(),
            voice_ctrl: Vec::new(),
            chip_regs: Vec::new(),
            buffered_frames: AtomicUsize::new(10),
            render_done: AtomicBool::new(false),
            total_frames,
            sample_rate: 44100,
        });
        let data = AudioData::Progressive(Arc::clone(&prog));

        let mut cursor = SongCursorState::new();
        // Step through the 10 buffered frames
        for _ in 0..10 {
            let (l, r, end) = cursor.step_frame(
                &data,
                total_frames,
                10,
                false,
                false,
                0,
                0,
                1.0,
                64,
                0.25,
                0.25,
                0,
                0,
            );
            assert!(!end);
            assert!(l > 0.0 && r < 0.0);
        }
        assert_eq!(cursor.frac_cursor as usize, 10);

        // Step while still buffering at avail=10: must NOT advance past 10, must NOT signal end, and must decay to silence
        let mut last_amp = 1.0_f32;
        for _ in 0..10 {
            let (l, r, end) = cursor.step_frame(
                &data,
                total_frames,
                10,
                false,
                false,
                0,
                0,
                1.0,
                64,
                0.25,
                0.25,
                0,
                0,
            );
            assert!(!end, "buffering must not stop playback");
            assert_eq!(cursor.frac_cursor as usize, 10, "cursor must not advance past buffered_frames");
            last_amp = l.abs().max(r.abs());
        }
        assert_eq!(last_amp, 0.0, "buffering must decay smoothly to silence");

        // Now chunk 2 arrives (buffered_frames advances to 20, render_done = true at end)
        for f in 10..20 {
            prog.samples[f * 2].store(0.4_f32.to_bits(), Ordering::Relaxed);
            prog.samples[f * 2 + 1].store(0.4_f32.to_bits(), Ordering::Relaxed);
        }
        prog.buffered_frames.store(20, Ordering::Release);

        let (l, r, end) = cursor.step_frame(
            &data,
            total_frames,
            20,
            false,
            false,
            0,
            0,
            1.0,
            64,
            0.25,
            0.25,
            0,
            0,
        );
        assert!(!end);
        assert!(l > 0.0 && r > 0.0, "playback must resume when buffered_frames advances");
        assert_eq!(cursor.frac_cursor as usize, 11);

        // Once render_done = true and cursor reaches avail=total, reached_end triggers after ramp_down
        prog.buffered_frames.store(100, Ordering::Release);
        prog.render_done.store(true, Ordering::Release);
        cursor.frac_cursor = 100.0;
        let mut ended = false;
        for _ in 0..10 {
            let (_, _, end) = cursor.step_frame(
                &data,
                total_frames,
                100,
                true,
                false,
                0,
                0,
                1.0,
                64,
                0.25,
                0.25,
                0,
                0,
            );
            if end {
                ended = true;
                break;
            }
        }
        assert!(ended, "reaching end of finished buffer must signal end");
    }

    fn wait_for_progressive_done(total_frames: usize) {
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(30);
        while crate::chipforge_audio_buffered_frames() < total_frames {
            assert!(
                std::time::Instant::now() < deadline,
                "progressive render timed out at {}/{}",
                crate::chipforge_audio_buffered_frames(),
                total_frames
            );
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
    }

    fn measure_active_rms_and_hf(sr: u32, start_f: usize, end_f: usize, hf_cutoff_hz: f32) -> (f32, f32) {
        let data = PLAYER.buffer.lock().unwrap().data.clone();
        assert!(data.is_render_done());
        let mut sum_sq = 0.0_f64;
        let n = (end_f - start_f).max(1);
        for f in start_f..end_f {
            let (l, r) = data.sample_lr(f);
            assert!(l.is_finite() && r.is_finite());
            let m = 0.5 * (l + r) as f64;
            sum_sq += m * m;
        }
        let rms = (sum_sq / n as f64).sqrt() as f32;

        const FFT_N: usize = 2048;
        let fft_start = start_f;
        let mut input = vec![0.0_f32; FFT_N];
        for (i, dst) in input.iter_mut().enumerate() {
            let (l, r) = data.sample_lr(fft_start + i);
            let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
            *dst = 0.5 * (l + r) * win;
        }
        let mut planner = RealFftPlanner::<f32>::new();
        let r2c = planner.plan_fft_forward(FFT_N);
        let mut spec = r2c.make_output_vec();
        r2c.process(&mut input, &mut spec).unwrap();
        let bin_hz = sr as f32 / FFT_N as f32;
        let min_k = ((hf_cutoff_hz / bin_hz).ceil() as usize).max(1);
        let mut hf_energy = 0.0_f32;
        for c in spec.iter().skip(min_k) {
            hf_energy += c.norm_sqr();
        }
        (rms, hf_energy)
    }

    #[test]
    fn test_chip_stateful_tracker_preview_vol_and_filter() {
        let _guard = AudioTestGuard::new(true);

        assert_eq!(std::mem::size_of::<NativeTrackerPreviewRow>(), 4);
        assert_eq!(std::mem::align_of::<NativeTrackerPreviewRow>(), 1);
        assert_eq!(std::mem::size_of::<NativeTrackerPreviewInst>(), 16);
        assert_eq!(std::mem::align_of::<NativeTrackerPreviewInst>(), 2);
        assert_eq!(std::mem::size_of::<NativeTrackerPreviewSong>(), 160);
        assert_eq!(std::mem::align_of::<NativeTrackerPreviewSong>(), 8);

        let sr = 22050_u32;
        let total_rows = 12_usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF4,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let wt_l = [0x21_u8, 0xFF]; // Sawtooth + Gate, then Stop
        let wt_r = [0x00_u8, 0x00];
        let ft_l = [0x90_u8, 0x00, 0xFF]; // LP mode, set cutoff, stop
        let ft_r = [0x01_u8, 0x0C, 0x00]; // res=0, voice0 mask=1, cutoff=0x0C (~548 Hz on 8580)
        let chip_is_6581 = [0_u8];

        let run_case = |vol_cmd_data: u8, ft_ptr_cmd: Option<u8>| -> (f32, f32) {
            let mut rows = vec![
                NativeTrackerPreviewRow {
                    note: 0xBD,
                    inst: 0,
                    cmd: 0,
                    data: 0,
                };
                3 * total_rows
            ];
            rows[0] = NativeTrackerPreviewRow {
                note: 0x60 + 48, // C-4
                inst: 1,
                cmd: 0x0D,
                data: vol_cmd_data,
            };
            if let Some(fp) = ft_ptr_cmd {
                rows[1] = NativeTrackerPreviewRow {
                    note: 0xBD,
                    inst: 0,
                    cmd: 0x0A,
                    data: fp,
                };
            }
            let song = NativeTrackerPreviewSong {
                num_sids: 1,
                multispeed: 1,
                sample_rate: sr,
                muted_voice_mask: 0,
                is_ntsc: 0,
                _pad0: 0,
                chip_is_6581: chip_is_6581.as_ptr(),
                total_rows,
                row_times: row_times.as_ptr(),
                rows: rows.as_ptr(),
                insts: insts.as_ptr(),
                num_insts: insts.len(),
                wt_l: wt_l.as_ptr(),
                wt_r: wt_r.as_ptr(),
                wt_len: wt_l.len(),
                pt_l: std::ptr::null(),
                pt_r: std::ptr::null(),
                pt_len: 0,
                ft_l: ft_l.as_ptr(),
                ft_r: ft_r.as_ptr(),
                ft_len: ft_l.len(),
                st_l: std::ptr::null(),
                st_r: std::ptr::null(),
                st_len: 0,
            };
            let frames = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
            assert!(frames > 25000);
            wait_for_progressive_done(frames);
            measure_active_rms_and_hf(sr, 4000, 24000, 1500.0)
        };

        let (rms_vol15, hf_bypass) = run_case(15, None);
        let (rms_vol4, _) = run_case(4, None);
        let (rms_filt, hf_filt) = run_case(15, Some(1));

        assert!(
            rms_vol15 > 0.05 && rms_vol4 > 0.005,
            "expected audible signal (vol15={rms_vol15}, vol4={rms_vol4})"
        );
        assert!(
            rms_vol4 < rms_vol15 * 0.45,
            "0x0D $D418 vol=4 (rms={rms_vol4}) should be clearly quieter than vol=15 (rms={rms_vol15})"
        );
        assert!(
            rms_filt > 0.01 && hf_bypass > 1.0,
            "expected audible filtered signal and strong bypass HF (rms_filt={rms_filt}, hf_bypass={hf_bypass})"
        );
        assert!(
            hf_filt < hf_bypass * 0.15,
            "0x0A LP filter at cutoff 0x0C should strongly attenuate >1.5kHz energy (hf_filt={hf_filt}, hf_bypass={hf_bypass})"
        );

        crate::chipforge_audio_stop();
    }

    #[test]
    fn test_chip_stateful_tracker_preview_progressive_chunks_and_commands() {
        let _guard = AudioTestGuard::new(true);

        let sr = 22050_u32;
        let total_rows = 40_usize; // 4.8s -> spans 3 chunks
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xC6,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 2,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 1,
            ft_ptr: 0,
            st_ptr: 1,
        }];
        let wt_l = [0x41_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];
        let pt_l = [0x84_u8, 0x08, 0x08, 0xFF];
        let pt_r = [0x00_u8, 0x10, 0xF0, 0x02];
        let st_l = [0x82_u8]; // calculated vibrato / porta
        let st_r = [0x04_u8];
        let chip_is_6581 = [0_u8, 1_u8]; // mixed 8580 + 6581

        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            6 * total_rows
        ];
        // SID 1 ch 0: note + 0x05 AD + 0x01 porta up + 0xBE keyoff
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0x05, data: 0x18 };
        rows[4] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x01, data: 1 };
        rows[12] = NativeTrackerPreviewRow { note: 0xBE, inst: 0, cmd: 0, data: 0 };
        rows[20] = NativeTrackerPreviewRow { note: 0x60 + 52, inst: 1, cmd: 0x06, data: 0xD4 };
        // SID 2 ch 3: note at 2.4s (second chunk) + 0x02 porta down
        rows[3 * total_rows + 20] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 1, cmd: 0, data: 0 };
        rows[3 * total_rows + 24] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x02, data: 1 };

        let song = NativeTrackerPreviewSong {
            num_sids: 2,
            multispeed: 1,
            sample_rate: sr,
            muted_voice_mask: 0,
            is_ntsc: 0,
            _pad0: 0,
            chip_is_6581: chip_is_6581.as_ptr(),
            total_rows,
            row_times: row_times.as_ptr(),
            rows: rows.as_ptr(),
            insts: insts.as_ptr(),
            num_insts: insts.len(),
            wt_l: wt_l.as_ptr(),
            wt_r: wt_r.as_ptr(),
            wt_len: wt_l.len(),
            pt_l: pt_l.as_ptr(),
            pt_r: pt_r.as_ptr(),
            pt_len: pt_l.len(),
            ft_l: std::ptr::null(),
            ft_r: std::ptr::null(),
            ft_len: 0,
            st_l: st_l.as_ptr(),
            st_r: st_r.as_ptr(),
            st_len: st_l.len(),
        };

        let total_frames = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert!(total_frames > (sr as usize) * 4);
        assert_eq!(crate::chipforge_audio_buffered_frames(), (sr as usize) * PROGRESSIVE_CHUNK_SECONDS);
        wait_for_progressive_done(total_frames);

        let _ = play_audio();
        crate::chipforge_audio_seek((sr as usize) * 3); // inside SID 2 note
        let mut scope = [0.0_f32; 128];
        assert!(get_voice_scope(3, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005), "SID 2 voice 3 scope should have signal");
        assert!(get_chip_scope(1, &mut scope));
        assert!(scope.iter().any(|&v| v.abs() > 0.005), "SID 2 chip scope should have signal");

        crate::chipforge_audio_stop();
    }

    fn make_unit_chunk_state(
        rows: Vec<NativeTrackerPreviewRow>,
        insts: Vec<NativeTrackerPreviewInst>,
        wt_l: Vec<u8>,
        wt_r: Vec<u8>,
        st_l: Vec<u8>,
        st_r: Vec<u8>,
    ) -> ChipChunkRenderState {
        let total_rows = rows.len() / 3;
        let row_schedule = (0..total_rows)
            .map(|r| RowSchedule {
                start_sample: r * 1000,
                end_sample: (r + 1) * 1000,
                n_ticks: 6,
            })
            .collect();
        ChipChunkRenderState {
            core: chipforge_sid_core::sng_player::Gt2TrackerCore {
                chips: vec![ChipPlayerState::new(false, 22050, 1, 0, 0)],
                total_rows,
                rows,
                insts,
                wt_l,
                wt_r,
                pt_l: Vec::new(),
                pt_r: Vec::new(),
                ft_l: Vec::new(),
                ft_r: Vec::new(),
                st_l,
                st_r,
            },
            row_schedule,
            cur_row: 0,
            cur_tick: 0,
            cur_sample: 0,
            tick_prepared: false,
            stereo_mode: 0,
            chip_scale: compute_chip_scale(1, 0),
            out: ProgressiveOutputState::new(22050, total_rows * 1000, [true, false, false, false, false, false, false, false, false]),
        }
    }

    #[test]
    fn test_tick0_cmd_set_sr_preserves_instrument_vibrato() {
        let insts = vec![NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xA6,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 1,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 1,
        }];
        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            6
        ];
        // Note-on row with 0x06 CmdSetSr must still run instrument st_ptr vibrato on ticks > 0.
        rows[0] = NativeTrackerPreviewRow {
            note: GT2_NOTE_MIN + 48,
            inst: 1,
            cmd: GT2_CMD_SET_SR,
            data: 0xD4,
        };
        let mut state = make_unit_chunk_state(rows, insts, vec![], vec![], vec![0x02], vec![0x20]);

        state.step_gt2_tick(0, 0, 6);
        let base_freq = state.chips[0].channels[0].freq;
        assert_eq!(state.chips[0].channels[0].sr, 0xD4);
        assert_eq!(state.chips[0].channels[0].st_ptr, 1);

        state.step_gt2_tick(0, 1, 6);
        let vib_freq = state.chips[0].channels[0].freq;
        assert_ne!(
            vib_freq, base_freq,
            "0x06 CmdSetSr on note-on row must not suppress instrument st_ptr vibrato"
        );
    }

    #[test]
    fn test_exec_wtbl_extended_fx_commands() {
        let insts = vec![NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xA6,
            gate_timer: 0x02,
            first_wave: 0x00,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let rows = vec![
            NativeTrackerPreviewRow {
                note: GT2_NOTE_MIN + 48,
                inst: 1,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            },
        ];
        // STBL: #1 = 0x0030 (fixed 48), #2 = 0x02,0x10 (vibrato speed 16)
        let st_l = vec![0x00, 0x02];
        let st_r = vec![0x30, 0x10];
        // WTBL:
        // 1: F1 01 (porta up from STBL #1 -> +48)
        // 2: F2 01 (porta down from STBL #1 -> -48)
        // 3: F3 01 (toneporta step toward target_freq by STBL #1)
        // 4: F4 02 (vibrato from STBL #2)
        // 5: FB A5 (filt_res = 0xA, filt_mask = 0x5)
        // 6: FC 77 (filt_cutoff = 0x77)
        // 7: F8 09 (jump wt_ptr -> 9)
        // 8: F1 00 (skipped by F8 09)
        // 9: FB 00 (stop filter -> ft_ptr=0, filt_mask=0)
        // 10: FF 00 (stop)
        let wt_l = vec![0xF1, 0xF2, 0xF3, 0xF4, 0xFB, 0xFC, 0xF8, 0xF1, 0xFB, 0xFF];
        let wt_r = vec![0x01, 0x01, 0x01, 0x02, 0xA5, 0x77, 0x09, 0x00, 0x00, 0x00];

        let mut state = make_unit_chunk_state(rows, insts, wt_l, wt_r, st_l, st_r);
        state.chips[0].channels[0].last_note = 48;
        state.chips[0].channels[0].wt_ptr = 1;

        // 1: F1 01
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].porta_speed, 0x30);

        // 2: F2 01
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].porta_speed, -0x30);

        // 3: F3 01
        state.chips[0].channels[0].freq = 1000;
        state.chips[0].channels[0].target_freq = 1100;
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].freq, 1000 + 0x30);

        // 4: F4 02
        let f_before_vib = state.chips[0].channels[0].freq;
        state.exec_wtbl(0, 0);
        assert_ne!(state.chips[0].channels[0].freq, f_before_vib);

        // 5: FB A5
        state.chips[0].ft_ptr = 3;
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].filt_res, 0x0A);
        assert_eq!(state.chips[0].filt_mask, 0x05);

        // 6: FC 77
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].filt_cutoff, 0x77);

        // 7: F8 09 -> wt_ptr becomes 9 (NOT 10)
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].channels[0].wt_ptr, 9);

        // 9: FB 00 -> stops filter, advances to 10 (FF 00) -> 0
        state.exec_wtbl(0, 0);
        assert_eq!(state.chips[0].ft_ptr, 0);
        assert_eq!(state.chips[0].filt_mask, 0);
        assert_eq!(state.chips[0].channels[0].wt_ptr, 0);
    }

    #[test]
    fn silent_or_muted_modulator_exposes_oscillator_scope_and_live_ctrl_tracks_wtbl() {
        // 1. Direct StatefulSidChip HW-modulator tap test: V0 silent/muted while V1 uses TRI+RM (0x15)
        let mut sid = StatefulSidChip::new(false, 44100, false);
        sid.write_hw_voice(
            0,
            crate::sid_model::SidVoiceRegs {
                ctrl: 0x10,
                freq: 0x1800,
                pw: 0x800,
                ad: 0x00,
                sr: 0xF0,
            },
            0.0,
        ); // muted TRI modulator, gate=0
        sid.write_hw_voice(
            1,
            crate::sid_model::SidVoiceRegs {
                ctrl: 0x15,
                freq: 0x2200,
                pw: 0x800,
                ad: 0x00,
                sr: 0xF0,
            },
            1.0,
        ); // audible TRI+RM carrier on V1
        let mut min_v0 = f32::MAX;
        let mut max_v0 = f32::MIN;
        for _ in 0..256 {
            let (_, vs) = sid.render_hw_sample_with_voices();
            min_v0 = min_v0.min(vs[0]);
            max_v0 = max_v0.max(vs[0]);
        }
        assert!(max_v0 - min_v0 > 0.25, "Expected active modulator oscillator scope when V1 uses RM, span={}", max_v0 - min_v0);

        // 2. Progressive GT2 tracker buffer captures muted modulator scope AND live per-tick ctrl
        let _guard = AudioTestGuard::new(true);
        let sr = 44100_u32;
        let row_times = [0.0_f64, 0.20, 0.40];
        let chip_is_6581 = [false];
        let mut rows = vec![
            NativeTrackerPreviewRow {
                note: 0xBD,
                inst: 0,
                cmd: 0,
                data: 0,
            };
            6
        ]; // 3 voices * 2 rows
        // Row 0 on V0 (voice 0): muted note driving freq for V1
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 2, cmd: 0, data: 0 };
        // Row 0 on V1 (voice 1): note C-4 with Inst 1 (firstwave 0x11 -> WT step 1 switches to 0x15 TRI+RM)
        rows[2] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };

        let insts = vec![
            NativeTrackerPreviewInst {
                ad: 0x00,
                sr: 0xF0,
                gate_timer: 0x02,
                first_wave: 0x11,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 1,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00,
                sr: 0xF0,
                gate_timer: 0x02,
                first_wave: 0x11,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 0,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
        ];
        // WTBL: 1 = 0x15 (TRI+RM), 0x00; 2 = 0xFF 0x01
        let wt_l = vec![0x15u8, 0xFF];
        let wt_r = vec![0x00u8, 0x01];

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            muted_voice_mask: 1, // mute V0!
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            wt_l: &wt_l,
            wt_r: &wt_r,
            ..Default::default()
        });
        assert!(total > 0);
        let _ = play_audio();
        crate::chipforge_audio_seek((sr as usize) / 10); // 100 ms in: after WTBL step 1

        let mut scope_v0 = [0.0_f32; 128];
        assert!(get_voice_scope(0, &mut scope_v0));
        assert!(scope_v0.iter().all(|&v| v == 0.0), "Live-muted V0 scope must be zeroed");
        assert!(get_voice_scope_at(0, (sr as usize) / 10, &mut scope_v0));
        assert!(scope_v0.iter().any(|&v| v.abs() > 0.02), "Muted modulator V0 should still display oscillator waveform in explicit-frame scope");

        let ctrl_v1 = get_voice_ctrl(1);
        assert!(ctrl_v1 >= 0 && (ctrl_v1 as u8 & 0x14) == 0x14, "Expected live V1 ctrl 0x14 (TRI+RM) from WTBL, got {ctrl_v1}");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn pattern_cmd_0x07_set_wave_updates_live_voice_ctrl() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        let row_times = [0.0f64, 0.12, 0.24];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: GT2_CMD_SET_WAVE, data: 0x21 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x41,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(total > 0);
        let _ = play_audio();
        crate::chipforge_audio_seek((sr as usize) * 15 / 100); // 150ms -> row 1 active
        let ctrl_v0 = get_voice_ctrl(0);
        assert_eq!(ctrl_v0, 0x21, "GT2_CMD_SET_WAVE (0x07) should switch V0 wave to 0x21");
        crate::chipforge_audio_stop();
    }

    #[test]
    fn live_voice_mute_mask_mutes_mix_and_scope_without_rerender() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        let row_times = [0.0f64, 0.25];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 }, // V0: C-4
            NativeTrackerPreviewRow { note: 0x60 + 60, inst: 1, cmd: 0, data: 0 }, // V1: C-5
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },      // V2: rest
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 1,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);
        let gen_before = PLAYER.buffer_gen.load(Ordering::Acquire);
        assert!(play_audio());
        let probe_frame = (sr as usize) / 10;
        crate::chipforge_audio_seek(probe_frame);

        let data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();
        let (unmuted_l, unmuted_r) = data.sample_lr_with_mute(probe_frame, 0, 0);
        assert!(unmuted_l.abs() > 1e-4 || unmuted_r.abs() > 1e-4);

        let mut scope0 = [0.0_f32; 128];
        let mut scope1 = [0.0_f32; 128];
        let mut chip_scope = [0.0_f32; 128];
        let mut master_scope = [0.0_f32; 128];
        let mut master_bins = [0.0_f32; 48];
        assert!(get_voice_scope(0, &mut scope0));
        assert!(get_voice_scope(1, &mut scope1));
        assert!(get_chip_scope(0, &mut chip_scope));
        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(scope0.iter().any(|&v| v.abs() > 0.02));
        assert!(scope1.iter().any(|&v| v.abs() > 0.02));
        assert!(chip_scope.iter().any(|&v| v.abs() > 0.02));
        assert!(master_scope.iter().any(|&v| v.abs() > 1e-3));
        assert!(master_bins.iter().any(|&b| b > 0.05));

        // Mute V0 & V2 live without re-rendering (leaving only V1 active)
        crate::chipforge_audio_set_live_voice_mute_mask(0b101);
        assert_eq!(PLAYER.buffer_gen.load(Ordering::Acquire), gen_before);
        assert!(get_voice_scope(0, &mut scope0));
        assert!(scope0.iter().all(|&v| v == 0.0), "Muted V0 live scope must be zeroed");
        assert!(get_voice_scope(1, &mut scope1));
        assert!(scope1.iter().any(|&v| v.abs() > 0.02), "Unmuted V1 live scope must stay active");

        assert!(get_chip_scope(0, &mut chip_scope));
        assert!(chip_scope.iter().any(|&v| v.abs() > 0.02), "Chip scope must remain active when V1 is unmuted");
        let chip_rms: f32 = (chip_scope.iter().map(|v| v * v).sum::<f32>() / chip_scope.len() as f32).sqrt();
        let v1_rms: f32 = (scope1.iter().map(|v| v * v).sum::<f32>() / scope1.len() as f32).sqrt();
        assert!((chip_rms - v1_rms).abs() < 0.08, "Chip scope with 1 of 2 voices muted should match V1 RMS (chip={chip_rms}, v1={v1_rms})");

        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(master_scope.iter().any(|&v| v.abs() > 1e-3), "Master scope must remain active when V1 is unmuted");
        assert!(master_bins.iter().any(|&b| b > 0.05), "Master FFT must remain active when V1 is unmuted");

        let (v0_only_l, _) = data.sample_lr_with_mute(probe_frame, 0b110, 0);
        let (v1_only_l, v1_only_r) = data.sample_lr_with_mute(probe_frame, 0b101, 0);
        let expected_v1 = soft_limit_sample(data.voice_mix_sample_f32(1, probe_frame));
        assert!((v1_only_l - expected_v1).abs() < 1e-5, "v1_only_l={v1_only_l}, expected={expected_v1}");
        assert!((v1_only_r - expected_v1).abs() < 1e-5, "v1_only_r={v1_only_r}, expected={expected_v1}");
        assert!(
            ((v0_only_l + v1_only_l) - unmuted_l).abs() < 0.01,
            "Sum of soloed V0+V1 ({}) should match unmuted hardware mix ({unmuted_l})",
            v0_only_l + v1_only_l
        );

        // Mute all 3 voices -> silent mix & zeroed voice/chip/master scopes + FFT bins
        crate::chipforge_audio_set_live_voice_mute_mask(0b111);
        assert_eq!(data.sample_lr_with_mute(probe_frame, 0b111, 0), (0.0, 0.0));
        assert!(get_voice_scope(1, &mut scope1));
        assert!(scope1.iter().all(|&v| v == 0.0));
        assert!(get_chip_scope(0, &mut chip_scope));
        assert!(chip_scope.iter().all(|&v| v == 0.0), "Chip scope must be zeroed when all voices are muted");
        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(master_scope.iter().all(|&v| v == 0.0), "Master scope must be zeroed when all voices are muted");
        assert!(master_bins.iter().all(|&b| b == 0.0), "Master FFT bins must be zeroed when all voices are muted");

        // Unmute V0+V1 live -> V0 scope & chip/master scopes return immediately without re-render
        crate::chipforge_audio_set_live_voice_mute_mask(0);
        assert_eq!(PLAYER.buffer_gen.load(Ordering::Acquire), gen_before);
        assert!(get_voice_scope(0, &mut scope0));
        assert!(scope0.iter().any(|&v| v.abs() > 0.02));
        assert!(get_chip_scope(0, &mut chip_scope));
        assert!(chip_scope.iter().any(|&v| v.abs() > 0.02));
        get_scope_and_spectrum(&mut master_scope, &mut master_bins);
        assert!(master_scope.iter().any(|&v| v.abs() > 1e-3));
        assert!(master_bins.iter().any(|&b| b > 0.05));

        crate::chipforge_audio_stop();
    }

    #[test]
    fn live_mute_and_solo_preserve_sid_filter_and_boundary_fades() {
        let _guard = AudioTestGuard::new(true);

        let sr = 22050_u32;
        let total_rows = 8_usize;
        let row_times: Vec<f64> = (0..=total_rows).map(|r| r as f64 * 0.12).collect();
        let insts = [NativeTrackerPreviewInst {
            ad: 0x08,
            sr: 0xF4,
            gate_timer: 0x02,
            first_wave: 0x09,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let wt_l = [0x21_u8, 0xFF];
        let wt_r = [0x00_u8, 0x00];
        let ft_l = [0x90_u8, 0x00, 0xFF]; // LP mode, cutoff=0x0C, stop
        let ft_r = [0x01_u8, 0x0C, 0x00]; // filter only voice 0 (mask=0x01)
        let chip_is_6581 = [false];

        let mut rows = vec![
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 };
            3 * total_rows
        ];
        // V0: C-4 filtered by FTBL #1 (LP @ 0x0C ~548 Hz)
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_SET_FILTER_PTR, data: 1 };
        // V1: C-5 unfiltered (bypassed)
        rows[total_rows] = NativeTrackerPreviewRow { note: 0x60 + 60, inst: 1, cmd: 0, data: 0 };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            wt_l: &wt_l,
            wt_r: &wt_r,
            ft_l: &ft_l,
            ft_r: &ft_r,
            ..Default::default()
        });
        assert!(total > 6000);
        wait_for_progressive_done(total);

        let data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();

        // 1. Boundary fade parity: frame 0 and last frame must be zero on both full mix and soloed V0
        assert_eq!(data.sample_lr_with_mute(0, 0, 0), (0.0, 0.0));
        assert_eq!(data.sample_lr_with_mute(0, 0b110, 0), (0.0, 0.0));
        assert_eq!(data.sample_lr_with_mute(total - 1, 0, 0), (0.0, 0.0));
        assert_eq!(data.sample_lr_with_mute(total - 1, 0b110, 0), (0.0, 0.0));

        // 2. Soloing filtered V0 (`mute_mask = 0b110`) must preserve LP filter attenuation (>1500 Hz)
        // compared to raw pre-filter oscilloscope tap `voice_sample_f32(0, f) * compute_chip_scale(1, 0)`
        let chip_scale_1s = compute_chip_scale(1, 0);
        const FFT_N: usize = 2048;
        let start_f = 4000usize;
        let mut solo_in = vec![0.0_f32; FFT_N];
        let mut raw_in = vec![0.0_f32; FFT_N];
        let mut solo_sq = 0.0_f64;
        for i in 0..FFT_N {
            let f = start_f + i;
            let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
            let (sl, sr_s) = data.sample_lr_with_mute(f, 0b110, 0);
            let solo_m = 0.5 * (sl + sr_s);
            solo_sq += (solo_m * solo_m) as f64;
            solo_in[i] = solo_m * win;
            raw_in[i] = data.voice_sample_f32(0, f) * chip_scale_1s * win;
        }
        let solo_rms = (solo_sq / FFT_N as f64).sqrt() as f32;
        assert!(solo_rms > 0.01, "Soloed filtered V0 must be audible (rms={solo_rms})");

        let mut planner = RealFftPlanner::<f32>::new();
        let r2c = planner.plan_fft_forward(FFT_N);
        let mut spec_solo = r2c.make_output_vec();
        let mut spec_raw = r2c.make_output_vec();
        r2c.process(&mut solo_in, &mut spec_solo).unwrap();
        r2c.process(&mut raw_in, &mut spec_raw).unwrap();
        let bin_hz = sr as f32 / FFT_N as f32;
        let min_k = ((1500.0 / bin_hz).ceil() as usize).max(1);
        let hf_solo: f32 = spec_solo.iter().skip(min_k).map(|c| c.norm_sqr()).sum();
        let hf_raw: f32 = spec_raw.iter().skip(min_k).map(|c| c.norm_sqr()).sum();
        assert!(hf_raw > 0.1, "Raw pre-filter sawtooth must have strong HF energy (hf_raw={hf_raw})");
        assert!(
            hf_solo < hf_raw * 0.15,
            "Soloed V0 mix must retain SID LP filter attenuation vs raw pre-filter tap (hf_solo={hf_solo}, hf_raw={hf_raw})"
        );

        // 3. Unmuted V1 (bypassed) + muted V0 must restore V1 HF energy
        let mut v1_in = vec![0.0_f32; FFT_N];
        for (i, dst) in v1_in.iter_mut().enumerate() {
            let win = 0.5 * (1.0 - (TAU * i as f32 / (FFT_N - 1) as f32).cos());
            let (l, r) = data.sample_lr_with_mute(start_f + i, 0b101, 0);
            *dst = 0.5 * (l + r) * win;
        }
        let mut spec_v1 = r2c.make_output_vec();
        r2c.process(&mut v1_in, &mut spec_v1).unwrap();
        let hf_v1: f32 = spec_v1.iter().skip(min_k).map(|c| c.norm_sqr()).sum();
        assert!(hf_v1 > hf_solo * 5.0, "Unfiltered V1 solo should have much higher HF than LP V0 (hf_v1={hf_v1}, hf_solo={hf_solo})");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn ntsc_flag_threads_ntsc_fps_into_chip_scheduler() {
        let row_times = [0.0_f64, 0.20, 0.40];
        let (pal_sched, _) = build_tracker_row_schedule(&row_times, 2, 44100, 1, false);
        let (ntsc_sched, _) = build_tracker_row_schedule(&row_times, 2, 44100, 1, true);
        assert_eq!(pal_sched[0].n_ticks, 10);
        assert_eq!(ntsc_sched[0].n_ticks, 12);

        let _guard = AudioTestGuard::new(true);
        let sr = 22050_u32;
        let chip_is_6581 = [0_u8];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let song = NativeTrackerPreviewSong {
            num_sids: 1,
            multispeed: 1,
            sample_rate: sr,
            muted_voice_mask: 0,
            is_ntsc: 1,
            _pad0: 0,
            chip_is_6581: chip_is_6581.as_ptr(),
            total_rows: 2,
            row_times: row_times.as_ptr(),
            rows: rows.as_ptr(),
            insts: insts.as_ptr(),
            num_insts: insts.len(),
            wt_l: std::ptr::null(),
            wt_r: std::ptr::null(),
            wt_len: 0,
            pt_l: std::ptr::null(),
            pt_r: std::ptr::null(),
            pt_len: 0,
            ft_l: std::ptr::null(),
            ft_r: std::ptr::null(),
            ft_len: 0,
            st_l: std::ptr::null(),
            st_r: std::ptr::null(),
            st_len: 0,
        };
        let frames = unsafe { crate::chipforge_audio_load_sid_preview_chips_progressive(&song) };
        assert_eq!(frames, (0.40 * sr as f64).round() as usize);
        wait_for_progressive_done(frames);
        crate::chipforge_audio_stop();
    }

    #[test]
    fn mos6581_filter_toggle_during_live_solo_matches_chip_filter_without_dc_mismatch() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [true];
        let row_times = [0.0f64, 0.10, 0.25, 0.40];
        let ft_l = [0x90u8, 0x00, 0xFF];
        let ft_r = [0x41u8, 0x38, 0x00];
        let insts = [
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x11,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x41,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];

        // 1. Reference: V0 alone through real MOS 6581 chip filter (`mute_mask = 0`), channel-major [ch][row]
        let rows_v0_only = [
            // Ch 0 (rows 0..3)
            NativeTrackerPreviewRow { note: 0x60 + 36, inst: 1, cmd: 0x0B, data: 0x00 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0A, data: 0x01 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0B, data: 0x00 },
            // Ch 1 (rows 0..3)
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            // Ch 2 (rows 0..3)
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let total_ref = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 3,
            row_times: &row_times,
            rows: &rows_v0_only,
            insts: &insts,
            ft_l: &ft_l,
            ft_r: &ft_r,
            ..Default::default()
        });
        wait_for_progressive_done(total_ref);
        let ref_data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();
        let ref_samples: Vec<f32> = (0..total_ref).map(|f| ref_data.sample_lr(f).0).collect();

        // 2. Multi-voice 6581 track (V0 + loud V1 at Ch 1 Row 0 = index 3) with V0 soloed via 0b110
        let mut rows_multi = rows_v0_only;
        rows_multi[3] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 2, cmd: 0, data: 0 };
        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            muted_voice_mask: 0b110,
            total_rows: 3,
            row_times: &row_times,
            rows: &rows_multi,
            insts: &insts,
            ft_l: &ft_l,
            ft_r: &ft_r,
            ..Default::default()
        });
        assert_eq!(total, total_ref);
        wait_for_progressive_done(total);
        let data = PLAYER.buffer.lock().unwrap_or_else(|e| e.into_inner()).data.clone();

        // Continuous clocking of voice_filters + voice_extfilts keeps solo V0 parity with
        // real chip filter across bypass -> LP -> bypass transitions (no -voice_dc step mismatch)
        let mut max_diff = 0.0_f32;
        for (f, &ref_s) in ref_samples.iter().enumerate().take(total) {
            let solo = data.sample_lr_with_mute(f, 0b110, 0).0;
            max_diff = max_diff.max((solo - ref_s).abs());
        }
        assert!(
            max_diff < 0.03,
            "MOS 6581 live-solo voice filter must match single-voice chip filter parity across filter switches (max_diff={max_diff})"
        );
        crate::chipforge_audio_stop();
    }

    #[test]
    fn get_chip_regs_and_at_expose_d400_d418_across_multi_sid() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false, true, false];
        let row_times = [0.0f64, 0.16, 0.32];
        // FTBL: 1 = LP ($90), Res=5, Mask=V1+V2 ($53), 2 = Cutoff $80, 3 = Jump 0 (stop)
        let ft_l = [0x90u8, 0x00, 0xFF];
        let ft_r = [0x53u8, 0x80, 0x00];
        // PTBL: 1 = Set pulse $0600 (0x86, 0x00), 2 = Jump 0
        let pt_l = [0x86u8, 0xFF];
        let pt_r = [0x00u8, 0x00];

        let insts = [
            // Inst 1: V0 lead on SID1 with PTBL + FTBL
            NativeTrackerPreviewInst {
                ad: 0x19, sr: 0xA6, gate_timer: 0x02, first_wave: 0x41,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 1, ft_ptr: 1, st_ptr: 0,
            },
            // Inst 2: Bass on SID2 without filter
            NativeTrackerPreviewInst {
                ad: 0x24, sr: 0x82, gate_timer: 0x02, first_wave: 0x21,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            // Inst 3: Pad on SID3 with wave $11
            NativeTrackerPreviewInst {
                ad: 0x55, sr: 0xF4, gate_timer: 0x02, first_wave: 0x11,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];

        // 9 channels * 2 rows (channel-major)
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 9 * 2];
        // SID1 V0 (ch 0): C-4 (0x60 + 48) + Inst 1; row 1: master vol $D09
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows[1] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0x0D, data: 0x09 };
        // SID2 V0 (ch 3): C-3 (0x60 + 36) + Inst 2; row 1: set wave $81
        rows[3 * 2] = NativeTrackerPreviewRow { note: 0x60 + 36, inst: 2, cmd: 0, data: 0 };
        rows[3 * 2 + 1] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: GT2_CMD_SET_WAVE, data: 0x81 };
        // SID3 V0 (ch 6): C-5 (0x60 + 60) + Inst 3
        rows[6 * 2] = NativeTrackerPreviewRow { note: 0x60 + 60, inst: 3, cmd: 0, data: 0 };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            num_sids: 3,
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            pt_l: &pt_l,
            pt_r: &pt_r,
            ft_l: &ft_l,
            ft_r: &ft_r,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let f_row0 = (sr as usize) / 20; // 50ms -> row 0
        let f_row1 = (sr as usize) / 4;  // 250ms -> row 1

        // Offline get_chip_regs_at works even before play_audio()
        let mut r0_chip0 = [0u8; 25];
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs_at(f_row0, 0, r0_chip0.as_mut_ptr(), 25) },
            1
        );
        let expected_c4_freq = gt2_note_to_freq_word(48).to_le_bytes();
        assert_eq!(r0_chip0[0], expected_c4_freq[0]);
        assert_eq!(r0_chip0[1], expected_c4_freq[1]);
        assert_eq!(u16::from_le_bytes([r0_chip0[2], r0_chip0[3]]), 0x0600);
        assert_eq!(r0_chip0[4], 0x41); // ctrl
        assert_eq!(r0_chip0[5], 0x19); // AD
        assert_eq!(r0_chip0[6], 0xA6); // SR
        assert_eq!(r0_chip0[21], 0x00); // CutLo
        assert_eq!(r0_chip0[22], 0x80); // CutHi
        assert_eq!(r0_chip0[23], 0x53); // Res=5, Mask=V1+V2
        assert_eq!(r0_chip0[24], 0x1F); // LP ($10) | Vol $F

        // SID2 and SID3 at row 0 have distinct voice/filter registers
        let r0_chip1 = get_chip_regs_at(1, f_row0).expect("SID2 regs should be available");
        let expected_c3_freq = gt2_note_to_freq_word(36).to_le_bytes();
        assert_eq!([r0_chip1[0], r0_chip1[1]], expected_c3_freq);
        assert_eq!(r0_chip1[4], 0x21);
        assert_eq!(r0_chip1[5], 0x24);
        assert_eq!(r0_chip1[6], 0x82);
        assert_eq!(r0_chip1[23], 0x00); // No filter on SID2

        let r0_chip2 = get_chip_regs_at(2, f_row0).expect("SID3 regs should be available");
        let expected_c5_freq = gt2_note_to_freq_word(60).to_le_bytes();
        assert_eq!([r0_chip2[0], r0_chip2[1]], expected_c5_freq);
        assert_eq!(r0_chip2[4], 0x11);
        assert_eq!(r0_chip2[5], 0x55);
        assert_eq!(r0_chip2[6], 0xF4);

        // Out-of-range chip or short buffer returns 0 / None
        assert!(get_chip_regs_at(3, f_row0).is_none());
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs_at(f_row0, 0, r0_chip0.as_mut_ptr(), 24) },
            0
        );

        // Live playback + seek updates chipforge_audio_get_chip_regs
        assert!(play_audio());
        crate::chipforge_audio_seek(f_row1);
        let mut r1_chip0 = [0u8; 25];
        let mut r1_chip1 = [0u8; 25];
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs(0, r1_chip0.as_mut_ptr(), 25) },
            1
        );
        assert_eq!(
            unsafe { crate::chipforge_audio_get_chip_regs(1, r1_chip1.as_mut_ptr(), 25) },
            1
        );
        assert_eq!(r1_chip0[24], 0x19); // LP ($10) | Vol $9 from row 1 cmd 0x0D
        assert_eq!(r1_chip1[4], 0x81);  // Wave $81 on SID2 from row 1 cmd 0x07

        crate::chipforge_audio_stop();
    }

    #[test]
    fn inline_arpeggio_0xy_cycles_pitch_per_tick_and_restores_base_note() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz, multispeed 1 => 0.02s/tick (882 samples/tick).
        // Row 0 = 5 ticks (0.10s) so row 0 ends on tick 4 (offset +3); Row 1 = 4 ticks (0.08s) with 000 must restore C-4!
        let row_times = [0.0f64, 0.10, 0.18];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09, sr: 0xF0, gate_timer: 0x82, first_wave: 0x41,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0 row 0: C-4 (48) + 037 (0, +3, +7); row 1: rest + 000
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NONE, data: 0x37 };
        rows[1] = NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: GT2_CMD_NONE, data: 0x00 };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let freq_at_tick = |t_sec: f64| -> u16 {
            let f = (t_sec * sr as f64).round() as usize;
            let regs = get_chip_regs_at(0, f).expect("regs must exist");
            u16::from_le_bytes([regs[0], regs[1]])
        };

        assert_eq!(freq_at_tick(0.01), gt2_note_to_freq_word(48), "tick 0 => +0 (C-4)");
        assert_eq!(freq_at_tick(0.03), gt2_note_to_freq_word(51), "tick 1 => +3 (D#4)");
        assert_eq!(freq_at_tick(0.05), gt2_note_to_freq_word(55), "tick 2 => +7 (G-4)");
        assert_eq!(freq_at_tick(0.07), gt2_note_to_freq_word(48), "tick 3 => +0 (C-4)");
        assert_eq!(freq_at_tick(0.09), gt2_note_to_freq_word(51), "tick 4 => +3 (D#4)");
        assert_eq!(freq_at_tick(0.11), gt2_note_to_freq_word(48), "row 1 tick 0 (000) must restore base C-4");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn note_delay_gxx_defers_gate_until_delay_tick_and_skips_over_tempo() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick; 6 ticks per row (0.12s/row)
        let row_times = [0.0f64, 0.12, 0.24];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09, sr: 0xF0, gate_timer: 0x02, first_wave: 0x41,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0 row 0: C-4 with G03 (gate off at ticks 0..2, on at tick 3..5)
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NOTE_DELAY, data: 0x03 };
        // V1 row 0: C-4 normal; row 1: E-4 with G08 (>= 6 ticks => skipped, keeps C-4!)
        rows[2] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows[3] = NativeTrackerPreviewRow { note: 0x60 + 52, inst: 1, cmd: GT2_CMD_NOTE_DELAY, data: 0x08 };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        // V0: gate bit 0 must be OFF at ticks 0, 1, 2 and ON at tick 3
        for t in [0.01, 0.03, 0.05] {
            assert_eq!(regs_at(t)[4] & 0x01, 0, "V0 gate must be OFF before G03 delay tick at t={t}");
        }
        let r_on = regs_at(0.07);
        assert_eq!(r_on[4] & 0x01, 1, "V0 gate must turn ON at G03 tick 3");
        assert_eq!(u16::from_le_bytes([r_on[0], r_on[1]]), gt2_note_to_freq_word(48));

        // V1: row 1 G08 (>= 6 ticks) must skip E-4 trigger and retain C-4 frequency
        let r_v1_row1 = regs_at(0.15);
        assert_eq!(
            u16::from_le_bytes([r_v1_row1[7], r_v1_row1[8]]),
            gt2_note_to_freq_word(48),
            "G08 >= tempo (6) must skip trigger and keep previous C-4"
        );

        crate::chipforge_audio_stop();
    }

    #[test]
    fn note_cut_sxx_clears_gate_bit_at_exact_tick_across_multispeed() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz with multispeed = 2 => 100 Hz ticks (0.01s/tick = 441 samples/tick), 0.06s = 6 ticks/row
        let row_times = [0.0f64, 0.06, 0.12];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09, sr: 0xF0, gate_timer: 0x82, first_wave: 0x41,
            vib_delay: 0, is_per_note_filter: 0, _pad: 0,
            wt_ptr: 0, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0 row 0: C-4 + S02 (gate ON at ticks 0, 1; OFF at tick 2..5)
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NOTE_CUT, data: 0x02 };
        // V1 row 0: D-4 + S00 (immediate cut at tick 0)
        rows[2] = NativeTrackerPreviewRow { note: 0x60 + 50, inst: 1, cmd: GT2_CMD_NOTE_CUT, data: 0x00 };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            multispeed: 2,
            sample_rate: sr,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        assert_eq!(regs_at(0.005)[4] & 0x01, 1, "V0 S02 tick 0 must have gate ON");
        assert_eq!(regs_at(0.015)[4] & 0x01, 1, "V0 S02 tick 1 must have gate ON");
        assert_eq!(regs_at(0.025)[4] & 0x01, 0, "V0 S02 tick 2 must cut gate OFF");
        assert_eq!(regs_at(0.045)[4] & 0x01, 0, "V0 S02 tick 4 must stay gate OFF");
        assert_eq!(regs_at(0.005)[7 + 4] & 0x01, 0, "V1 S00 tick 0 must cut gate immediately");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn live_synth_cmd_note_on_velocity_and_update_params_roundtrip() {
        let mut wt_wave = [0u8; 16];
        wt_wave[0] = 0x41;
        let mut g = SidGenome {
            ad: 0x00,
            sr: 0xF0,
            firstwave: 0x41,
            wt_len: 1,
            wt_wave,
            wt_note: [0u8; 16],
            wt_loop: -1,
            pt_init: 0x0800,
            ..Default::default()
        };

        let mut fs = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0x90,
            filt_cutoff: 0x38,
            filt_res: 3,
            filt_voice_mask: 0x01,
            ..Default::default()
        };

        let note = SidPreviewNote {
            start_sec: 0.0,
            dur_sec: 1.0,
            pitch: 60,
            dyn_val: 0.95,
            genome: g,
            filter: fs,
            has_filter: 1,
        };

        let mut synth = LiveSidSynth::new();
        synth.set_sample_rate(44100);
        apply_live_synth_cmd(
            &mut synth,
            LiveSynthCmd::NotesOn(Box::new(LiveNotesOnCmd {
                notes: [note; 6],
                inst_ids: [4; 6],
                count: 1,
                key_pitch: note.pitch,
                velocity: 0.5,
                is_6581: false,
                multispeed: 1,
                auto_release_sec: 0.0,
            })),
        );
        assert!(synth.is_any_active());

        let mut peak = 0.0f32;
        for _ in 0..4410 {
            peak = peak.max(synth.render_sample(44100).abs());
        }
        assert!(peak > 0.02, "live cmd NoteOn should produce audible output, got {peak}");

        g.ad = 0x15;
        g.sr = 0xC6;
        fs.filt_cutoff = 0xA0;
        apply_live_synth_cmd(
            &mut synth,
            LiveSynthCmd::UpdateParams {
                inst_id: 4,
                patch: SidSynthPatch {
                    genome: g,
                    filter: fs,
                    has_filter: 1,
                },
            },
        );
        assert!(synth.is_any_active());

        apply_live_synth_cmd(&mut synth, LiveSynthCmd::NoteOff { pitch: 60 });
        for _ in 0..44100 {
            let _ = synth.render_sample(44100);
        }
        assert!(!synth.is_any_active(), "NoteOff should release and deactivate voice after release tail");
    }

    #[test]
    fn note_delay_g01_after_held_note_triggers_full_hard_restart() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick; 6 ticks/row (0.12s/row)
        let row_times = [0.0f64, 0.12, 0.24, 0.36];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x09,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x41,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 3];
        // V0 row 0: C-4 held; row 1: E-4 with G01; row 2: G-4 with G02
        rows[0] = NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 };
        rows[1] = NativeTrackerPreviewRow {
            note: 0x60 + 52,
            inst: 1,
            cmd: GT2_CMD_NOTE_DELAY,
            data: 0x01,
        };
        rows[2] = NativeTrackerPreviewRow {
            note: 0x60 + 55,
            inst: 1,
            cmd: GT2_CMD_NOTE_DELAY,
            data: 0x02,
        };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 3,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        // Row 0 tick 5 (0.11s): still held (next_row is G01 delayed, so row 0 doesn't gate off)
        let r0_t5 = regs_at(0.11);
        assert_eq!(r0_t5[4] & 0x01, 1, "Row 0 must remain gated before G01 row");

        // Row 1 (0.12s..0.24s) tick 0 (0.13s): G01 must run Hard Restart (gate=0, AD=00, SR=00)
        let r1_t0 = regs_at(0.13);
        assert_eq!(r1_t0[4] & 0x01, 0, "G01 tick 0 must drop gate bit for Hard Restart");
        assert_eq!(r1_t0[5], 0x00, "G01 tick 0 HR must zero AD");
        assert_eq!(r1_t0[6], 0x00, "G01 tick 0 HR must zero SR");

        // Row 1 tick 1 (0.15s): G01 triggers E-4 (gate=1, AD=09, SR=F0)
        let r1_t1 = regs_at(0.15);
        assert_eq!(r1_t1[4] & 0x01, 1, "G01 tick 1 must re-trigger gate ON");
        assert_eq!(r1_t1[5], 0x09);
        assert_eq!(r1_t1[6], 0xF0);
        assert_eq!(u16::from_le_bytes([r1_t1[0], r1_t1[1]]), gt2_note_to_freq_word(52));

        // Row 2 (0.24s..0.36s): G02 with hr_ticks=2 must run full 2 HR ticks at tick 0 and tick 1
        let r2_t0 = regs_at(0.25);
        let r2_t1 = regs_at(0.27);
        let r2_t2 = regs_at(0.29);
        assert_eq!(r2_t0[4] & 0x01, 0, "G02 tick 0 must run HR tick 1/2");
        assert_eq!(r2_t0[5], 0x00);
        assert_eq!(r2_t1[4] & 0x01, 0, "G02 tick 1 must run HR tick 2/2");
        assert_eq!(r2_t1[5], 0x00);
        assert_eq!(r2_t2[4] & 0x01, 1, "G02 tick 2 must trigger G-4");
        assert_eq!(u16::from_le_bytes([r2_t2[0], r2_t2[1]]), gt2_note_to_freq_word(55));

        crate::chipforge_audio_stop();
    }

    #[test]
    fn inline_arp_0xy_before_tone_porta_3xx_starts_from_base_note_and_preserves_wtbl_pitch() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick. Row 0 = 5 ticks (0.10s, ends on tick 4 = +3), Row 1 = 4 ticks (0.08s)
        let row_times = [0.0f64, 0.10, 0.18];
        // Speed table entry 1 = 0x0040 (64 freq units/tick)
        let st_l = [0x00u8];
        let st_r = [0x40u8];
        // WTBL for Inst 2: step 1 sets relative +12 semitones, step 2 stops
        let wt_l = [0x41u8, 0xFF];
        let wt_r = [0x0Cu8, 0x00];
        let insts = [
            NativeTrackerPreviewInst {
                ad: 0x09,
                sr: 0xF0,
                gate_timer: 0x82,
                first_wave: 0x41,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 0,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x09,
                sr: 0xF0,
                gate_timer: 0x82,
                first_wave: 0x41,
                vib_delay: 0,
                is_per_note_filter: 0,
                _pad: 0,
                wt_ptr: 1,
                pt_ptr: 0,
                ft_ptr: 0,
                st_ptr: 0,
            },
        ];
        let mut rows = vec![NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 }; 3 * 2];
        // V0: Row 0 C-4 (48) + 037 (tick 4 ends on +3 = D#4); Row 1 G-4 (55) + 301 (tone-porta from C-4!)
        rows[0] = NativeTrackerPreviewRow {
            note: 0x60 + 48,
            inst: 1,
            cmd: GT2_CMD_NONE,
            data: 0x37,
        };
        rows[1] = NativeTrackerPreviewRow {
            note: 0x60 + 55,
            inst: 0,
            cmd: GT2_CMD_TONE_PORTA,
            data: 0x01,
        };
        // V1: Row 0 C-4 (48) + Inst 2 (WTBL +12 on tick 1) + 037; Row 1 rest + 037
        rows[2] = NativeTrackerPreviewRow {
            note: 0x60 + 48,
            inst: 2,
            cmd: GT2_CMD_NONE,
            data: 0x37,
        };
        rows[3] = NativeTrackerPreviewRow {
            note: 0xBD,
            inst: 0,
            cmd: GT2_CMD_NONE,
            data: 0x37,
        };

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            wt_l: &wt_l,
            wt_r: &wt_r,
            st_l: &st_l,
            st_r: &st_r,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let v0_freq_at = |t_sec: f64| -> u16 {
            let f = (t_sec * sr as f64).round() as usize;
            let regs = get_chip_regs_at(0, f).expect("regs must exist");
            u16::from_le_bytes([regs[0], regs[1]])
        };
        let v1_freq_at = |t_sec: f64| -> u16 {
            let f = (t_sec * sr as f64).round() as usize;
            let regs = get_chip_regs_at(0, f).expect("regs must exist");
            u16::from_le_bytes([regs[7], regs[8]])
        };

        // V0: Row 0 tick 4 was D#4 (51). Row 1 tick 0 (301) must start from base C-4 (48), NOT D#4!
        let base_c4 = gt2_note_to_freq_word(48);
        assert_eq!(v0_freq_at(0.09), gt2_note_to_freq_word(51));
        assert_eq!(
            v0_freq_at(0.11),
            base_c4,
            "3xx after 0xy must start portamento from un-shifted base note C-4"
        );
        assert_eq!(
            v0_freq_at(0.13),
            base_c4 + 0x40,
            "301 tick 1 must step +0x40 from base C-4"
        );

        // V1: Tick 0 is C-4 (48), tick 1..4 use WTBL +12 (60) + arp offset (3, 7, 0, 3)
        assert_eq!(v1_freq_at(0.01), gt2_note_to_freq_word(48), "V1 tick 0 => C-4");
        assert_eq!(v1_freq_at(0.03), gt2_note_to_freq_word(63), "V1 tick 1 => C-5 + 3");
        assert_eq!(v1_freq_at(0.05), gt2_note_to_freq_word(67), "V1 tick 2 => C-5 + 7");
        assert_eq!(
            v1_freq_at(0.07),
            gt2_note_to_freq_word(60),
            "V1 tick 3 (%3==0) must preserve WTBL +12 (C-5) rather than clobbering to C-4"
        );

        crate::chipforge_audio_stop();
    }

    #[test]
    fn pattern_cmd_0x07_set_wave_not_clobbered_by_tick0_exec_wtbl() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        let row_times = [0.0f64, 0.12];
        // V0: Inst 1 (FirstWave=0, WtPtr=1 -> [0x41/0x00, 0x81/0x03, 0xFF/0x00]) + 721 on tick 0
        // V1: Inst 2 (FirstWave=0, WtPtr=4 -> [0x41/0x00, 0xFF/0x00]) + 711 on tick 0
        let wt_l = [0x41u8, 0x81, 0xFF, 0x41, 0xFF];
        let wt_r = [0x00u8, 0x03, 0x00, 0x00, 0x00];
        let insts = [
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x00,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 1, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
            NativeTrackerPreviewInst {
                ad: 0x00, sr: 0xF0, gate_timer: 0x02, first_wave: 0x00,
                vib_delay: 0, is_per_note_filter: 0, _pad: 0,
                wt_ptr: 4, pt_ptr: 0, ft_ptr: 0, st_ptr: 0,
            },
        ];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_SET_WAVE, data: 0x21 },
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 2, cmd: GT2_CMD_SET_WAVE, data: 0x11 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 1,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            wt_l: &wt_l,
            wt_r: &wt_r,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let f_tick0 = (0.01 * sr as f64).round() as usize;
        let f_tick1 = (0.03 * sr as f64).round() as usize;
        let regs_t0 = get_chip_regs_at(0, f_tick0).expect("tick 0 regs");
        let regs_t1 = get_chip_regs_at(0, f_tick1).expect("tick 1 regs");

        assert_eq!(regs_t0[4], 0x21, "Tick-0 721 must not be overwritten by FirstWave=0 WTBL step 1 (0x41)");
        assert_eq!(regs_t1[4], 0x81, "Tick-1 WTBL step 2 (0x81) should still advance after tick-0 721");
        assert_eq!(u16::from_le_bytes([regs_t1[0], regs_t1[1]]), gt2_note_to_freq_word(51), "WTBL step 2 +3 offset");

        assert_eq!(regs_t0[11], 0x11, "V1 tick-0 711 must not be overwritten by 1-step WTBL (0x41)");
        assert_eq!(regs_t1[11], 0x11, "V1 tick-1 must remain 0x11 because WTBL step 1 already consumed on tick 0");

        crate::chipforge_audio_stop();
    }

    #[test]
    fn wtbl_fa_runs_filterexec_same_tick_and_f4_vibrato_parity() {
        let _guard = AudioTestGuard::new(true);
        let sr = 44100u32;
        let chip_is_6581 = [false];
        // PAL 50Hz => 0.02s/tick; 6 ticks/row (0.12s/row)
        let row_times = [0.0f64, 0.12];
        // STBL #1 = 0x84, 0x04 (calc vib cmp=4, shift=4)
        let st_l = [0x84u8];
        let st_r = [0x04u8];
        // FTBL:
        // 1: 90 21 (LP, res=2, mask=1), 2: 00 40 (cut=0x40), 3: FF 00
        // 4: C0 72 (HP, res=7, mask=2), 5: 00 98 (cut=0x98), 6: FF 00
        let ft_l = [0x90u8, 0x00, 0xFF, 0xC0, 0x00, 0xFF];
        let ft_r = [0x21u8, 0x40, 0x00, 0x72, 0x98, 0x00];
        // WTBL:
        // Inst 1 (FirstWave=0x41, StPtr=1, VibDelay=1, WtPtr=1):
        //   1: F4 01 (steps vib once on tick 1 — must NOT double-step with st_ptr=1!)
        //   2: F4 00 (stops st_ptr vibrato on tick 2)
        //   3: FA 04 (jumps FTBL to row 4 -> takes effect on tick 3!)
        //   4: FE 00
        let wt_l = [0xF4u8, 0xF4, 0xFA, 0xFE];
        let wt_r = [0x01u8, 0x00, 0x04, 0x00];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x82,
            first_wave: 0x41,
            vib_delay: 1,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 1,
            pt_ptr: 0,
            ft_ptr: 1,
            st_ptr: 1,
        }];
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: GT2_CMD_NONE, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];

        let total = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            total_rows: 1,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            wt_l: &wt_l,
            wt_r: &wt_r,
            ft_l: &ft_l,
            ft_r: &ft_r,
            st_l: &st_l,
            st_r: &st_r,
            ..Default::default()
        });
        assert!(total > 0);
        wait_for_progressive_done(total);

        let regs_at = |t_sec: f64| -> [u8; 25] {
            let f = (t_sec * sr as f64).round() as usize;
            get_chip_regs_at(0, f).expect("regs must exist")
        };

        let base_freq = gt2_note_to_freq_word(48);
        let (_, expected_vib_spd) = calc_gt2_vibrato_speed(48, st_l[0], st_r[0]);

        // Tick 0: FirstWave=0x41 skips WTBL; freq == base_freq; FTBL row 1 (cut=0x40, res=2, mask=1)
        let r0 = regs_at(0.01);
        assert_eq!(u16::from_le_bytes([r0[0], r0[1]]), base_freq);
        assert_eq!(r0[22], 0x40);
        assert_eq!(r0[23], 0x21);

        // Tick 1: WTBL F4 01 steps vibrato ONCE (must NOT double-step via st_ptr=1!)
        let r1 = regs_at(0.03);
        let f1 = u16::from_le_bytes([r1[0], r1[1]]) as i32;
        assert_eq!(
            (f1 - base_freq as i32).abs(),
            expected_vib_spd,
            "WTBL $F4 > 0 with st_ptr > 0 must step vibrato exactly once per tick"
        );

        // Tick 2: WTBL F4 00 clears st_ptr vibrato -> freq holds steady at f1 on tick 2 & tick 3
        let r2 = regs_at(0.05);
        assert_eq!(u16::from_le_bytes([r2[0], r2[1]]) as i32, f1);

        // Tick 3: WTBL FA 04 triggers FTBL row 4 on the SAME tick (cut=0x98, res=7, mask=2, HP=0x40)
        let r3 = regs_at(0.07);
        assert_eq!(u16::from_le_bytes([r3[0], r3[1]]) as i32, f1);
        assert_eq!(r3[22], 0x98);
        assert_eq!(r3[23], 0x72);
        assert_eq!(r3[24] & 0x70, 0x40);

        crate::chipforge_audio_stop();
    }

    #[test]
    fn export_current_wav_respects_live_voice_mute_mask() {
        let _guard = AudioTestGuard::new(true);
        let sr = 22050_u32;
        let row_times = [0.0_f64, 0.25, 0.50];
        let chip_is_6581 = [false];
        // Channel-major [ch][row]: V0 plays a loud saw note, V1 & V2 are completely silent.
        let rows = [
            NativeTrackerPreviewRow { note: 0x60 + 48, inst: 1, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
            NativeTrackerPreviewRow { note: 0xBD, inst: 0, cmd: 0, data: 0 },
        ];
        let insts = [NativeTrackerPreviewInst {
            ad: 0x00,
            sr: 0xF0,
            gate_timer: 0x02,
            first_wave: 0x21,
            vib_delay: 0,
            is_per_note_filter: 0,
            _pad: 0,
            wt_ptr: 0,
            pt_ptr: 0,
            ft_ptr: 0,
            st_ptr: 0,
        }];

        let read_max_abs = |path: &std::path::Path| -> i16 {
            let bytes = std::fs::read(path).expect("read exported wav");
            assert!(bytes.len() > 44);
            bytes[44..]
                .as_chunks::<2>()
                .0
                .iter()
                .map(|c| i16::from_le_bytes([c[0], c[1]]).saturating_abs())
                .max()
                .unwrap_or(0)
        };

        struct StemTestCleanup(std::path::PathBuf, std::path::PathBuf);
        impl Drop for StemTestCleanup {
            fn drop(&mut self) {
                let _ = std::fs::remove_file(&self.0);
                let _ = std::fs::remove_file(&self.1);
            }
        }

        let tmp = std::env::temp_dir();
        let pid = std::process::id();
        let p_v0 = tmp.join(format!("cf_test_stem_v0_{pid}.wav"));
        let p_v1 = tmp.join(format!("cf_test_stem_v1_{pid}.wav"));
        let _cleanup = StemTestCleanup(p_v0.clone(), p_v1.clone());

        // V0 solo (`mute_mask = 0b110`) must carry real audio.
        let f0 = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            muted_voice_mask: 0b110,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(f0 > 0);
        wait_for_progressive_done(f0);
        export_current_wav(p_v0.to_str().unwrap()).expect("export v0 wav");

        // V1 solo (`mute_mask = 0b101`) must be completely silent (NOT full mix!).
        let f1 = load_sid_preview_chips_progressive_slices(&TrackerSongSlices {
            chip_is_6581: TrackerSongSlices::chip_flags_from(&chip_is_6581),
            sample_rate: sr,
            muted_voice_mask: 0b101,
            total_rows: 2,
            row_times: &row_times,
            rows: &rows,
            insts: &insts,
            ..Default::default()
        });
        assert!(f1 > 0);
        wait_for_progressive_done(f1);
        export_current_wav(p_v1.to_str().unwrap()).expect("export v1 wav");

        let peak_v0 = read_max_abs(&p_v0);
        let peak_v1 = read_max_abs(&p_v1);
        drop(_cleanup);

        assert!(peak_v0 > 1000, "Expected audible V0 stem, got peak {peak_v0}");
        assert_eq!(peak_v1, 0, "Expected silent V1 stem when muted, got peak {peak_v1}");
    }

    #[test]
    fn compute_chip_scale_equalizes_max_bus_gain_across_sids_and_stereo_modes() {
        for stereo_mode in 0u8..=2u8 {
            for n_sids in 1usize..=3usize {
                let scale = compute_chip_scale(n_sids, stereo_mode);
                let (mut sum_l, mut sum_r) = (0.0_f32, 0.0_f32);
                for c in 0..n_sids {
                    let (gl, gr) = vice_chip_gains(c * 3, stereo_mode);
                    sum_l += gl * scale;
                    sum_r += gr * scale;
                }
                let max_bus = sum_l.max(sum_r);
                assert!(
                    (max_bus - BASE_1SID_SAFE_SCALE).abs() < 1e-5,
                    "n_sids={n_sids} mode={stereo_mode}: max_bus={max_bus} expected {BASE_1SID_SAFE_SCALE}"
                );
            }
        }
    }

    #[test]
    fn song_cursor_step_frame_covers_loop_crossfade_fractional_speed_and_stereo_modes() {
        // 1. Loop wrap-around + crossfade (has_loop = true, xfade_len = 4)
        let n = 16usize;
        let mut samples = Vec::with_capacity(n * 2);
        for i in 0..n {
            // Frame i: L = i * 0.05, R = -(i * 0.05) so loop end (0.45) differs starkly from loop start (0.10)
            let v = i as f32 * 0.05;
            samples.push(v);
            samples.push(-v);
        }
        let data = AudioData::Static {
            samples: Arc::new(samples),
            voice_mono: Arc::new(Vec::new()),
            total_frames: n,
            sample_rate: 48_000,
        };

        let mut cur = SongCursorState::new();
        // Step through frames 0..10 with loop [2..10), ramp_up = 1.0 (instant full env_gain > 0.05)
        for _ in 0..10 {
            let (_l, _r, done) = cur.step_frame(&data, n, n, true, true, 2, 10, 1.0, 4, 1.0, 0.1, 0, 0);
            assert!(!done);
        }
        // Now frac_cursor == 10.0 >= l_end (10); next step must wrap to l_start (2) and crossfade from frame 9 (0.45) to frame 2 (0.10)
        let (l_xf0, r_xf0, done0) = cur.step_frame(&data, n, n, true, true, 2, 10, 1.0, 4, 1.0, 0.1, 0, 0);
        assert!(!done0);
        // At xfade step 0: alpha = 1.0 - 4/4 = 0.0 -> output equals xfade_from (frame 9: +0.45, -0.45)
        assert!((l_xf0 - 0.45).abs() < 1e-5, "expected xfade start L=0.45, got {l_xf0}");
        assert!((r_xf0 - (-0.45)).abs() < 1e-5, "expected xfade start R=-0.45, got {r_xf0}");
        assert!((cur.frac_cursor - 3.0).abs() < 1e-9, "expected cursor at l_start+1=3.0, got {}", cur.frac_cursor);

        // Subsequent crossfade steps blend linearly toward loop body (frame 3..5)
        let (l_xf1, _, _) = cur.step_frame(&data, n, n, true, true, 2, 10, 1.0, 4, 1.0, 0.1, 0, 0);
        // At step 1: alpha = 0.25, target frame 3 is 0.15, from is 0.45 -> 0.45 + 0.25*(0.15 - 0.45) = 0.375
        assert!((l_xf1 - 0.375).abs() < 1e-5, "expected blended L=0.375, got {l_xf1}");

        // 2. Fractional speed resampling: step = 0.5 and step = 1.5
        let mut cur_half = SongCursorState::new();
        let (l0, _, _) = cur_half.step_frame(&data, n, n, true, false, 0, n, 0.5, 4, 1.0, 0.1, 0, 0);
        let (l_half, _, _) = cur_half.step_frame(&data, n, n, true, false, 0, n, 0.5, 4, 1.0, 0.1, 0, 0);
        assert!((l0 - 0.0).abs() < 1e-6);
        // Halfway between frame 0 (0.0) and frame 1 (0.05) -> 0.025
        assert!((l_half - 0.025).abs() < 1e-5, "expected 0.5x interpolated L=0.025, got {l_half}");
        assert!((cur_half.frac_cursor - 1.0).abs() < 1e-9);

        let mut cur_fast = SongCursorState::new();
        let _ = cur_fast.step_frame(&data, n, n, true, false, 0, n, 1.5, 4, 1.0, 0.1, 0, 0);
        let (l_1p5, _, _) = cur_fast.step_frame(&data, n, n, true, false, 0, n, 1.5, 4, 1.0, 0.1, 0, 0);
        // At cursor 1.5: halfway between frame 1 (0.05) and frame 2 (0.10) -> 0.075
        assert!((l_1p5 - 0.075).abs() < 1e-5, "expected 1.5x interpolated L=0.075, got {l_1p5}");
        assert!((cur_fast.frac_cursor - 3.0).abs() < 1e-9);

        // 3. Stereo modes 1 and 2 on 2-SID voice_mono (chip 0 active, chip 1 muted via mute_mask = 0b111_000)
        let mut voice_mono = vec![vec![0i16; n]; 6];
        voice_mono[0] = vec![16384i16; n]; // Chip 0 Voice 0 active
        voice_mono[3] = vec![16384i16; n]; // Chip 1 Voice 3 muted by mask
        let data_2sid = AudioData::Static {
            samples: Arc::new(vec![0.0; n * 2]),
            voice_mono: Arc::new(voice_mono),
            total_frames: n,
            sample_rate: 48_000,
        };
        let mut cur_m1 = SongCursorState::new();
        let (l_m1, r_m1, _) = cur_m1.step_frame(&data_2sid, n, n, true, false, 0, n, 1.0, 4, 1.0, 0.1, 0b111_000, 1);
        assert!(l_m1 > 0.05 && r_m1.abs() < 1e-5, "stereo_mode 1 must hard-pan Chip 0 left: L={l_m1}, R={r_m1}");

        let mut cur_m2 = SongCursorState::new();
        let (l_m2, r_m2, _) = cur_m2.step_frame(&data_2sid, n, n, true, false, 0, n, 1.0, 4, 1.0, 0.1, 0b111_000, 2);
        assert!(l_m2 > r_m2 * 2.5 && r_m2 > 0.01, "stereo_mode 2 must pan Chip 0 left with headphone crossfeed: L={l_m2}, R={r_m2}");
    }

    #[test]
    fn gain_db_and_export_wav_normalized_behave_accurately() {
        let _guard = AudioTestGuard::new(true);
        set_audio_gain_db(6.0206);
        let g = get_audio_gain_linear();
        assert!((g - 2.0).abs() < 0.01, "expected +6 dB ~= 2.0x linear, got {g}");
        set_audio_gain_db(99.0);
        let g_max = get_audio_gain_linear();
        assert!((g_max - 10.0f32.powf(18.0 / 20.0)).abs() < 1e-3, "gain must clamp to +18 dB, got {g_max}");
        set_audio_gain_db(f32::NAN);
        assert_eq!(get_audio_gain_linear(), 1.0);

        let frames = 16usize;
        let samples = vec![0.25f32; frames * 2];
        if let Ok(mut g) = PLAYER.buffer.lock() {
            g.data = AudioData::Static {
                samples: Arc::new(samples),
                voice_mono: Arc::new(Vec::new()),
                total_frames: frames,
                sample_rate: 44_100,
            };
        }
        let tmp = std::env::temp_dir().join("chipforge_lufs_norm_test.wav");
        let tmp_str = tmp.to_string_lossy().to_string();
        export_current_wav_normalized(&tmp_str, 0.0).expect("export 0 dB");
        let raw0 = std::fs::read(&tmp).expect("read 0 dB wav");
        let s0 = i16::from_le_bytes([raw0[44], raw0[45]]);
        let expected0 = (0.25f32 * 32767.0).round() as i16;
        assert_eq!(s0, expected0, "0 dB export must be bit-exact");

        export_current_wav_normalized(&tmp_str, 6.0206).expect("export +6 dB");
        let raw6 = std::fs::read(&tmp).expect("read +6 dB wav");
        let s6 = i16::from_le_bytes([raw6[44], raw6[45]]);
        let expected6 = (0.5f32 * 32767.0).round() as i16;
        assert!((s6 - expected6).abs() <= 2, "+6 dB export expected ~{expected6}, got {s6}");

        export_current_wav_normalized(&tmp_str, 18.0).expect("export +18 dB clamped");
        let raw18 = std::fs::read(&tmp).expect("read +18 dB wav");
        let s18 = i16::from_le_bytes([raw18[44], raw18[45]]);
        assert_eq!(s18, 32767, "extreme boost must clamp cleanly at +1.0 / 32767");
        let _ = std::fs::remove_file(&tmp);
        set_audio_gain_db(0.0);
    }
