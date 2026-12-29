use super::*;

    #[test]
    fn filter_mask_zero_preserved_in_compute_and_apply_resid_fp() {
        for is_6581 in [false, true] {
            let renderer = FastGt2SidRenderer::new(44100, is_6581, 1);
            let g = SidGenome {
                firstwave: 0x21,
                wt_len: 1,
                wt_wave: {
                    let mut w = [0u8; 16];
                    w[0] = 0x21;
                    w
                },
                ..Default::default()
            };

            let (dry, n_frames, has_t0, _) =
                renderer.synthesize_prefilter_dry_with_len_detuned_exact_ex(
                    &g, 60, 0.25, 1.0, 1, false, 0.0, false, None, None,
                );
            let unfiltered = renderer.apply_filter_to_dry_ex(
                &dry, n_frames, has_t0, None, 0, false, false, 60,
            );

            // 1. FTBL with explicit 0x0 voice mask even when filt_voice_mask is non-zero (0x01)
            // Use HP mode (0xC0) at high cutoff (0xF0) so filtering strongly attenuates the 261 Hz sawtooth.
            let mut fs_ftbl_zero = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0xC0,
                filt_cutoff: 0xF0,
                filt_res: 0x08,
                filt_voice_mask: 0x01,
                ft_len: 2,
                ft_loop: -1,
                ..Default::default()
            };
            fs_ftbl_zero.ft_l[0] = 0xC0;
            fs_ftbl_zero.ft_r[0] = 0x80; // res=8, mask=0x00
            fs_ftbl_zero.ft_l[1] = 0x00;
            fs_ftbl_zero.ft_r[1] = 0xF0;

            let (_, _, fmodes) = renderer.compute_filter_frames_raw(Some(&fs_ftbl_zero), 4, 60);
            assert!(
                fmodes.iter().all(|&m| (m & 0x0F) == 0x00),
                "compute_filter_frames_raw must preserve ft_r & 0x0F == 0, got {fmodes:?}"
            );

            let masked_zero = renderer.apply_filter_to_dry_ex(
                &dry, n_frames, has_t0, Some(&fs_ftbl_zero), 0, false, false, 60,
            );
            if !is_6581 {
                let max_diff_ftbl: f32 = unfiltered
                    .iter()
                    .zip(masked_zero.iter())
                    .map(|(a, b)| (a - b).abs())
                    .fold(0.0f32, f32::max);
                assert!(
                    max_diff_ftbl < 1e-4,
                    "8580 FTBL mask 0x00 must match unfiltered (max_diff={max_diff_ftbl})"
                );
            } else {
                // On 6581, mode=HP with mask=0x00 still models intermixing_leaks from vf,
                // but does NOT high-pass attenuate the voice (unlike mask=0x01 at cutoff 0xF0).
                let mut fs_ftbl_one = fs_ftbl_zero;
                fs_ftbl_one.ft_r[0] = 0x81; // res=8, mask=0x01
                let masked_one = renderer.apply_filter_to_dry_ex(
                    &dry, n_frames, has_t0, Some(&fs_ftbl_one), 0, false, false, 60,
                );
                let rms = |buf: &[f32]| -> f32 {
                    (buf.iter().map(|&x| x * x).sum::<f32>() / buf.len().max(1) as f32).sqrt()
                };
                let rms_unfilt = rms(&unfiltered);
                let rms_zero = rms(&masked_zero);
                let rms_one = rms(&masked_one);
                assert!(
                    (rms_zero - rms_unfilt).abs() < 0.05 && rms_zero > rms_one * 1.5,
                    "6581 FTBL mask 0x00 must bypass HP cutoff (unfilt={rms_unfilt:.4}, zero={rms_zero:.4}, filtered={rms_one:.4})"
                );
            }

            // 2. Static filt_voice_mask == 0x00 must also preserve 0x00 in compute_filter_frames_raw
            let fs_static_zero = FilterSpec {
                filt_enabled: 1,
                filt_mode: 0x90,
                filt_cutoff: 0x10,
                filt_res: 0x08,
                filt_voice_mask: 0x00,
                ..Default::default()
            };
            let (_, _, static_fmodes) = renderer.compute_filter_frames_raw(Some(&fs_static_zero), 4, 60);
            assert!(
                static_fmodes.iter().all(|&m| (m & 0x0F) == 0x00),
                "compute_filter_frames_raw must preserve filt_voice_mask == 0, got {static_fmodes:?}"
            );
        }
    }

    #[test]
    fn pt_len_nonzero_runs_pulse_exec_and_init_pw_in_frames_and_sequence() {
        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let mut g = SidGenome {
            ad: 0x00,
            sr: 0xF0,
            firstwave: 0x09,
            pt_init: 0x0700,
            wt_len: 2,
            wt_loop: -1,
            pt_len: 3,
            pt_loop: 1,
            ..Default::default()
        };
        // WTBL starts on triangle, then switches to pulse via $F7 0x41
        g.wt_wave[0] = 0x11;
        g.wt_note[0] = 0x00;
        g.wt_wave[1] = 0xF7;
        g.wt_note[1] = 0x41;
        // PTBL: row 0 sets 0x0240 (1 frame), row 1 ramps +0x20 for 2 ticks
        g.pt_l[0] = 0x82;
        g.pt_r[0] = 0x40;
        g.pt_l[1] = 0x02;
        g.pt_r[1] = 0x20;
        g.pt_l[2] = 0x02;
        g.pt_r[2] = 0xE0;

        let vf = renderer.build_voice_frames_ex(&g, 60, 0.30, 1.0, 1, false, None, None, 0.0);
        assert_eq!(vf.frame_pw[0], 0x0240, "build_voice_frames_ex must initialize PW from pt_l[0]/pt_r[0]");
        assert_eq!(vf.frame_pw[1], 0x0240, "frame 1 executes PTBL row 0 (0x82 0x40)");
        assert_eq!(vf.frame_pw[2], 0x0260, "frame 2 must step PTBL row 1 (+0x20) when pt_len > 0");
        assert_eq!(vf.frame_pw[3], 0x0280);

        // synthesize_channel_sequence_dry must also initialize from pt_l[0]/pt_r[0] and step PTBL
        // (verified by comparing against identical genome with static pt_init=0x0700 & pt_len=0)
        let mut g_static = g;
        g_static.pt_len = 0;
        let seq_pt = renderer.synthesize_channel_sequence_dry(&[(0.0, 0.25, &g, 60, 1.0)], 0.30);
        let seq_static = renderer.synthesize_channel_sequence_dry(&[(0.0, 0.25, &g_static, 60, 1.0)], 0.30);
        let diff_rms = (seq_pt
            .iter()
            .zip(seq_static.iter())
            .map(|(a, b)| (a - b) * (a - b))
            .sum::<f32>()
            / seq_pt.len() as f32)
            .sqrt();
        assert!(
            diff_rms > 0.01,
            "sequence dry render with pt_len > 0 must use PTBL PW instead of static pt_init (diff_rms={diff_rms})"
        );
    }

    #[test]
    fn vibrato_check_requires_valid_cmp_and_shift_when_has_vib_zero() {
        let renderer = FastGt2SidRenderer::new(44100, false, 1);
        let mut g = SidGenome {
            firstwave: 0x41,
            has_vib: 0,
            vibdelay: 2,
            vib_cmp: 0,
            vib_shift: 0,
            wt_len: 1,
            ..Default::default()
        };
        g.wt_wave[0] = 0x41;
        g.wt_note[0] = 0x00;

        let vf = renderer.build_voice_frames_ex(&g, 60, 0.30, 1.0, 1, false, None, None, 0.0);
        let f0 = vf.frame_freq[0];
        assert!(
            vf.frame_freq.iter().all(|&f| f == f0),
            "leftover vibdelay with has_vib=0 and zero vib_cmp/vib_shift must not modulate pitch"
        );
    }

    #[test]
    fn sequence_render_respects_per_voice_ftbl_mask() {
        let g = SidGenome {
            role_ch: 0, // voice_bit = 0x01
            firstwave: 0x21,
            wt_len: 1,
            wt_wave: {
                let mut w = [0u8; 16];
                w[0] = 0x21;
                w
            },
            ..Default::default()
        };

        let mut fs_other_voice = FilterSpec {
            filt_enabled: 1,
            filt_mode: 0xC0,
            filt_cutoff: 0xF0,
            filt_res: 0x08,
            filt_voice_mask: 0x01,
            ft_len: 2,
            ft_loop: -1,
            ..Default::default()
        };
        fs_other_voice.ft_l[0] = 0xC0;
        fs_other_voice.ft_r[0] = 0x82; // res=8, mask=0x02 (voice 2 only, NOT role_ch 0)
        fs_other_voice.ft_l[1] = 0x00;
        fs_other_voice.ft_r[1] = 0xF0;

        let mut fs_this_voice = fs_other_voice;
        fs_this_voice.ft_r[0] = 0x81; // res=8, mask=0x01 (voice 1)

        let tier = SidSequenceTier {
            layer_offset: 0,
            layer_count: 1,
            voices_per_chip: 1,
            target_chip: 0,
            is_same_chip: 1,
            _pad: 0,
        };
        let note = SidSequenceNote {
            start_sec: 0.0,
            gate_sec: 0.25,
            midi_pitch: 60,
            velocity_dyn: 1.0,
            channel: 0,
            tier_index: 0,
        };
        let render = |f: FilterSpec| {
            let layer = SequenceLayerSpec {
                genome: g,
                filter: f,
                detune_cents: 0.0,
                vol: 15,
            };
            render_sidfont_sequence_stereo_with_voices(
                &[tier],
                &[layer],
                &[note],
                SidSequenceRenderConfig {
                    total_sec: 0.30,
                    is_6581: false,
                    multispeed: 1,
                    aa_decimation: false,
                    sample_rate: 44100,
                },
            )
            .0
        };

        let wav_unfilt = render(FilterSpec::default());
        let wav_other = render(fs_other_voice);
        let wav_this = render(fs_this_voice);

        let max_diff_unfilt = wav_unfilt
            .iter()
            .zip(wav_other.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);
        let max_diff_filt = wav_this
            .iter()
            .zip(wav_other.iter())
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);

        assert!(
            max_diff_unfilt < 1e-4,
            "sequence render with FTBL mask 0x02 for role_ch 0 must bypass filter (diff={max_diff_unfilt})"
        );
        assert!(
            max_diff_filt > 0.05,
            "sequence render with FTBL mask 0x02 must differ from active HP mask 0x01 (diff={max_diff_filt})"
        );
    }

    #[test]
    fn apply_filter_keytrack_clamps_6581_8580_floors_and_scales_with_pitch_slope() {
        // kt_idx = 0 (bits 4..6 == 0) or midi_pitch == 60 -> exact identity
        assert_eq!(apply_filter_keytrack(0x40, 84, 0x05, false), 0x40);
        assert_eq!(apply_filter_keytrack(0x40, 60, 0x45, false), 0x40);
        assert_eq!(apply_filter_keytrack(0x50, 60, 0x45, true), 0x50);

        // 8580 kt=100% (0x40) tracks upward with higher pitch and downward to >= 0x04 floor
        let c_up_8580 = apply_filter_keytrack(0x40, 72, 0x45, false);
        let c_half_8580 = apply_filter_keytrack(0x40, 72, 0x25, false); // 50%
        let c_dn_8580 = apply_filter_keytrack(0x10, 24, 0x45, false);
        assert!(c_up_8580 > 0x40, "higher pitch must raise cutoff on 8580: {c_up_8580:#x}");
        assert!(c_half_8580 > 0x40 && c_half_8580 < c_up_8580, "50% keytrack must lie between 0% and 100%: {c_half_8580:#x} vs {c_up_8580:#x}");
        assert!(c_dn_8580 >= 0x04, "8580 cutoff must respect 0x04 floor: {c_dn_8580:#x}");
        assert_eq!(apply_filter_keytrack(0xFF, 108, 0x45, false), 0xFF);

        // 6581 respects 0x34 floor and tracks upward on higher pitch
        let c_dn_6581 = apply_filter_keytrack(0x40, 20, 0x45, true);
        let c_up_6581 = apply_filter_keytrack(0x60, 84, 0x45, true);
        assert!(c_dn_6581 >= 0x34, "6581 cutoff must respect 0x34 floor: {c_dn_6581:#x}");
        assert!(c_up_6581 > 0x60, "6581 keytrack must raise cutoff for higher pitch: {c_up_6581:#x}");
    }

    #[test]
    fn sanitize_pulsetable_clamps_bounds_for_plain_and_comb_pulse_waves() {
        // Plain pulse wave: clamps pt_init to [0x0018, 0x08C0], attack end to [0x0018, 0x0A00], lfo to <= 0x0E40
        let mut g_plain = SidGenome {
            wt_len: 1,
            wt_wave: [0x41; 16],
            pt_init: 0x0FFF,
            pt_att_ticks: 200,
            pt_att_delta: 80,
            pt_lfo_ticks: 200,
            pt_lfo_speed: 60,
            ..Default::default()
        };
        sanitize_pulsetable(&mut g_plain);
        assert!((0x0018..=0x08C0).contains(&g_plain.pt_init));
        assert!(g_plain.pt_att_ticks <= 127);
        assert!(g_plain.pt_att_delta <= 32 && g_plain.pt_att_delta >= -32);
        let base_pw = g_plain.pt_init as i32 + (g_plain.pt_att_ticks as i32) * (g_plain.pt_att_delta as i32);
        assert!((0x0018..=0x0A00).contains(&base_pw));
        assert!(base_pw + (g_plain.pt_lfo_ticks as i32) * (g_plain.pt_lfo_speed as i32) <= 0x0E40);

        // Combined pulse wave (0x51/0x61/0x71): tighter bounds [0x0200, 0x0760], lfo <= 0x07E0
        let mut g_comb = SidGenome {
            wt_len: 1,
            wt_wave: [0x61; 16],
            pt_init: 0x0005,
            pt_att_ticks: 100,
            pt_att_delta: -20,
            pt_lfo_ticks: 100,
            pt_lfo_speed: 25,
            ..Default::default()
        };
        sanitize_pulsetable(&mut g_comb);
        assert!((0x0200..=0x0760).contains(&g_comb.pt_init));
        let comb_base = g_comb.pt_init as i32 + (g_comb.pt_att_ticks as i32) * (g_comb.pt_att_delta as i32);
        assert!((0x01C0..=0x07A0).contains(&comb_base));
        assert!(comb_base + (g_comb.pt_lfo_ticks as i32) * (g_comb.pt_lfo_speed as i32) <= 0x07E0);

        // Zero lfo speed zeroes both lfo fields
        let mut g_nolfo = SidGenome {
            wt_len: 1,
            wt_wave: [0x41; 16],
            pt_init: 0x0400,
            pt_lfo_ticks: 50,
            pt_lfo_speed: 0,
            ..Default::default()
        };
        sanitize_pulsetable(&mut g_nolfo);
        assert_eq!(g_nolfo.pt_lfo_ticks, 0);
        assert_eq!(g_nolfo.pt_lfo_speed, 0);
    }
