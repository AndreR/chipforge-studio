using ChipForge.Tools.Commands;

namespace ChipForge.Tools;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        string cmd = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        try
        {
            return cmd switch
            {
                "selfcheck" => SelfCheckCommand.Run(rest),
                "audit-static" => AuditStaticCommand.Run(rest),
                "bench-instr" => BenchInstrCommand.Run(rest),
                "bench-p2" => BenchP2Command.Run(rest),
                "gm-bank" => GmBankCommand.Run(rest),
                "roundtrip" => RoundtripCommand.Run(rest),
                "sidfont-build" => SidFontBuildCommand.Run(rest),
                "sidfont-discover" => SidFontBuildCommand.RunDiscover(rest),
                "sidfont-info" => SidFontBuildCommand.RunInfo(rest),
                "sidfont-unpack" => SidFontPackCommands.RunUnpack(rest),
                "sidfont-pack" => SidFontPackCommands.RunPack(rest),
                "sidfont-sync-assets" => SidFontPackCommands.RunSyncAssets(rest),
                "sidfont-bundle-assets" => SidFontPackCommands.RunBundleAssets(rest),
                "sidfont-merge-profiles" => SidFontPackCommands.RunMergeProfiles(rest),
                "sidfont-refresh-visuals" => SidFontBuildCommand.RunRefreshVisuals(rest),
                "sidfont-sync" => SidFontSyncCommand.Run(rest),
                "sidfont-migrate-rm" => SidFontSyncCommand.RunMigrateRm(rest),
                "hvsc-extract" => HvscExtractCommand.Run(rest),
                "hvsc-audit" => HvscAuditCommand.Run(rest),
                "medieval-export" => HvscExtractCommand.RunMedievalExport(rest),
                "convert" => ConvertCommand.Run(rest),
                "verify-audio" => VerifyAudioCommand.Run(rest),
                "audio-judge" => AudioJudgeCommand.Run(rest),
                "eval-dir" => EvaluateCommand.Run(rest),
                "audio2sid" => Audio2SidCommand.Run(rest),
                _ => UnknownCommand(cmd),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: '{cmd}'");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            ChipForge.Tools - Static instrument & coverage audit utilities

            Usage:
              ChipForge.Tools <command> [options]

            Commands:
              selfcheck     Convert representative base instruments and inspect genome/audio sanity
                            Options: --model 8580|6581 --rate 22050 --wav-dir <dir>
              audit-static  Full 71x71 similarity matrix, 128-program SF2 coverage, and corpus usage
                            Options: --out <dir> (required) --sf2 <path> --rate 22050 --model 8580|6581
                                     --pitches 48,60,72 --corpus <dir> --recursive --corpus-limit 40 --wav-pairs
              bench-instr   Benchmark native optimizer budgets and seed modes with determinism check
                            Options: --out <dir> (required) --sf2 <path> --rate 22050 --model 8580|6581
                                     --programs 0,19,24,40,52,56,68,73 --iters 140,400,1200
                                     --seed-mode mapped|best|both --coverage <coverage_matrix.csv> --workers 1
              bench-p2      Run Phase-2 search experiments, ablation, and CPU scaling benchmarks
                            Options: --out <dir> (required) --sf2 <path> --rate 22050 --model 8580|6581
                                     --coverage <coverage_matrix.csv> --workers 1
              gm-bank       Generate resumable pre-tuned GM instrument bank (program x reg x dur)
                            Options: --out <dir> (required) --sf2 <path> --rate 22050 --model 8580|6581
                                     --effort fast|normal|thorough|exhaustive --iters 400 --restarts 1 --workers 1
                                     --max-wt-rows 1..16 --intra-threads auto|0|1 --programs all|0,24,... --regs low,mid,high --durs short,long
                                     --seed-mode best|mapped|both --coverage <csv> --resume --limit-minutes <N>
              roundtrip     Export gm-bank genomes through Core emitter/reader and verify render parity
                            Options: --bank <path> (required) --out <report.json> --rate 22050 --model 8580|6581
              sidfont-build Build resumable .sidfont v2 multi-profile archive (manifest, split entries, SDFV v3 visuals)
                            Options: --out <file.sidfont> (required) --sf2 <path> --model 8580|6581 --multispeed 1|2|4 --profile <chip_Nx>
                                     --effort draft|studio|master|fast|normal|thorough|exhaustive --rate <Hz> --iters <N>
                                     --restarts <N> --max-restarts <N> --workers <N> --dynamic-workers --max-dynamic-workers <N> --intra-threads auto|0|1
                                     --programs all|none|0,24,... --drums all|none|35..81 --combos all|none|id1,id2,... --combos-json <path> --regs low,mid,high --durs short,long,sustained --velocities soft,mid,hard
                                     --legato --reevaluate --improve --improve-above <loss> --auto-trainer --target-loss <loss>
                                     --deviation-min <delta> --deviation-metric max|alias|outlier --cross-sid --same-chip-mv --mv-only --compact
                                     --detect-ghost-hits --bucket-drain --no-crosseval --use-neural-seeds[=true|false] --seed-mode mapped|best|both --coverage <csv>
                                     --progress-json <path> --id <str> --name <str> --author <str> --description <str> --license <str> --resume --limit-minutes <N>
              sidfont-discover Reverse-discover SID patches into a .sidseeds bucket store for sidfont-build
                            Options: --out <file.sidfont> (required) --sf2 <path> --model 8580|6581 --multispeed 1|2|4 --rate <Hz>
                                     --programs all|none|0,24,... --drums all|none|35..81 --regs low,mid,high --durs short,long,sustained --velocities soft,mid,hard
                                     --patches <N|0> --bucket-target <1..256> --bucket-cap <4..256> --threshold <score> --limit-minutes <N>
              sidfont-info  Print manifest metadata, coverage stats, category counts, and median losses
                            Usage: sidfont-info <file.sidfont> [--profile <key>] [--json] [--min-corr <f>] [--max-db <f>]
              sidfont-unpack Unpack .sidfont v2 into git-friendly sidfonts-src/<pack>/ + visual CAS cache
                            Options: --in <file.sidfont> --out <dir> [--visual-store <dir>] [--release-tag <tag>] [--bundle-file <name>] [--bundle-sha256 <hex>]
              sidfont-pack  Pack sidfonts-src/<pack>/ back into .sidfont v2 (auto-syncs missing visuals from GitHub Release)
                            Options: --src <dir> --out <file.sidfont> [--visual-store <dir>] [--bundle <local.sdfvb>] [--no-sync]
              sidfont-sync-assets Download missing visual records referenced by sidfonts-src/*/visuals.lock.json
                            Options: [--src-root sidfonts-src] [--visual-store .cache/sidfont-visuals] [--bundle <local.sdfvb>]
              sidfont-bundle-assets Build a single Paeth+Deflate SDFB visual bundle and optionally update visuals.lock.json
                            Options: --out <bundle.sdfvb> [--src-root sidfonts-src] [--visual-store .cache/sidfont-visuals] [--release-tag <tag>] [--update-locks]
              sidfont-merge-profiles Combine single-profile .sidfont v2 packs into one multi-profile pack with shared visuals (enforces matching source_sf2)
                            Options: --in <a.sidfont> --in <b.sidfont> ... --out <merged.sidfont> [--id <id>] [--name <name>] [--default-profile <key>] [--allow-override]
              sidfont-sync  Incrementally import & tick-rescale tiers between multispeed .sidfont profiles (lower->higher or higher->lower)
                            Options: --base <src.sidfont> --target <dst.sidfont> [--base-profile <key>] [--target-profile <key>] [--out <out.sidfont>] [--sf2 <path>] [--force] [--no-eval] [--upgrade-legacy-loss]
              hvsc-extract  Extract classic C64 SID instruments from HVSC (.sid) & GoatTracker2 (.sng/.ins) into a .sidfont pack
                            Options: [--out <file.sidfont>] [--hvsc-dir <dir>] [--gt2-dir <dir>] [--model 8580|6581] [--max-sids N] [--max-instruments N]
              convert       Convert MIDI to .sng/.sid using stacked .sidfont packs (and optional Rust fallback)
                            Options: <input.mid> [-o <out.sng>] [--sidfont <pack.sidfont>] [--audio-refs <audio_refs.json>] [--sf2 <file.sf2>] [--model 8580|6581] [--sid-models <csv>] [--sids 1|2|3] [--multispeed 1|2|4] [--autotune [always]] [--mix-opt] [--fidelity] [--eval-dir <dir>] (use `convert --help` for all flags)
              verify-audio  Full-song SID audio audit (clipping, DC, silence drops, section loudness, spectral drift vs MIDI+SF2)
                            Options: <input.sng> [--midi <file.mid>] [--sf2 <file.sf2>] [--sid-model 8580|6581] [--multispeed N] [--sid-wav <out.wav>] [--ref-wav <out.wav>]
              audio-judge   Psychoacoustic defect clustering in compact CCF-1 format (wav|sng)
                            Options: wav <in.wav> | sng <in.sng> [--model 8580|6581] [--multispeed N] [--stereo 0|1|2] [--no-loop-wrap] [--json <out.json>] [--all]
              eval-dir      Recursive MIDI directory benchmark ranked by note retention (optionally audio fidelity)
                            Options: <dir> [--sidfont <pack.sidfont>] [--sf2 <file.sf2>] [--sids 1|2|3] [--multispeed 1|2|4] [--mix-opt] [--audio] [--json <out>] [--csv <out>]
              audio2sid     Transcribe audio (MP3/OGG/FLAC/WAV) via Python prototype and convert with direct-audio autotuning
                            Options: --in <audio> [--out <out.sng|sid>] [--sidfont <pack.sidfont>] [--sids 1|2|3] [--chip 8580|6581] [--effort fast|normal|thorough] [--python <exe>]
            """);
    }
}
