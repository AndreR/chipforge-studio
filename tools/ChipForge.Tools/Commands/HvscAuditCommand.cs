using System.Collections.Concurrent;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

public static class HvscAuditCommand
{
    public static int Run(string[] args)
    {
        var ap = ArgParser.Parse(args);
        string hvscDir = ap.GetString("hvsc-dir") ?? @"C:\C64\C64Music\MUSICIANS";
        int limit = ap.GetInt("limit", 0); // 0 = all files
        int traceFrames = Math.Clamp(ap.GetInt("frames", 2400), 100, 5000);
        int maxSubtunes = Math.Clamp(ap.GetInt("max-subtunes", 6), 1, 32);

        if (!Directory.Exists(hvscDir))
        {
            Console.Error.WriteLine($"HVSC directory not found: {hvscDir}");
            return 1;
        }

        var allSids = Directory.GetFiles(hvscDir, "*.sid", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        List<string> targetSids;
        if (limit <= 0 || limit >= allSids.Count)
        {
            targetSids = allSids;
        }
        else
        {
            targetSids = new List<string>(limit);
            for (int i = 0; i < limit; i++)
                targetSids.Add(allSids[(int)((long)i * allSids.Count / limit)]);
        }

        Console.WriteLine($"[hvsc-audit] Total={allSids.Count}, Scanning={targetSids.Count}, Frames={traceFrames}, MaxSubtunes={maxSubtunes}...");

        var ctrlSongCounts = new ConcurrentDictionary<byte, int>();
        var filterModeSongCounts = new ConcurrentDictionary<byte, int>();
        int songsOk = 0;
        int subtunesOk = 0;
        int notesTotal = 0;
        int noteFastNegDrop = 0;       // drop <-1 st within first 6 frames (true kick/tom/laser)
        int noteFastWideArp = 0;       // jump >+12 st within first 6 frames
        int notePosArp3Plus = 0;       // 3+ distinct positive steps within first 12 frames
        int noteFastPitchSlide = 0;    // continuous slide within first 12 frames
        int noteOver16WtRows = 0;      // >16 distinct compressed WT state changes inside 1 note
        int noteMultiStagePw = 0;
        int noteHardPwJump = 0;
        int notePwExtremeLow = 0;
        int notePwExtremeHigh = 0;
        int noteMultiStageFilter = 0;
        int noteFilterModeSwitch = 0;
        int noteFilterCutoffLow = 0;
        int noteFilterResMod = 0;
        int noteTestBitReset = 0;
        int noteGateOffWaveTail = 0;
        int noteAdsrMidChange = 0;
        int noteDynamicModRatio = 0;
        int noteFixedModRatio = 0;
        int songsWithDigiVolMod = 0;

        var exampleByPattern = new ConcurrentDictionary<string, string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Parallel.ForEach(
            targetSids,
            () => new PsidRegisterTracer(),
            (sidPath, loopState, tracer) =>
            {
                byte[] data;
                try { data = File.ReadAllBytes(sidPath); }
                catch { return tracer; }

                if (!PsidRegisterTracer.TryParse(data, out var hdr, out _, out _))
                    return tracer;

                int numSubs = Math.Clamp((int)hdr.Songs, 1, maxSubtunes);
                string relName = Path.GetRelativePath(hvscDir, sidPath);
                var songCtrls = new HashSet<byte>();
                var songFltModes = new HashSet<byte>();
                bool songOkAny = false;
                bool songHasDigiVol = false;

                for (int sub = 0; sub < numSubs; sub++)
                {
                    List<byte[]> frames;
                    try { frames = tracer.TraceSongFrames(data, sub, traceFrames); }
                    catch { continue; }
                    if (frames.Count < 16)
                        continue;

                    songOkAny = true;
                    Interlocked.Increment(ref subtunesOk);

                    int volChanges = 0;
                    byte prevVol = (byte)(frames[0][0x18] & 0x0F);
                    for (int f = 1; f < frames.Count; f++)
                    {
                        byte v4 = (byte)(frames[f][0x18] & 0x0F);
                        if (v4 != prevVol) { volChanges++; prevVol = v4; }
                    }
                    if (volChanges > frames.Count / 3)
                        songHasDigiVol = true;

                    for (int v = 0; v < 3; v++)
                    {
                        int vOff = v * 7;
                        int modOff = ((v + 2) % 3) * 7;
                        bool prevGate = false;

                        for (int f = 1; f < frames.Count - 4; f++)
                        {
                            byte ctrl0 = frames[f][vOff + 4];
                            bool gate0 = (ctrl0 & 0x01) != 0;
                            ushort freq0 = (ushort)(frames[f][vOff] | (frames[f][vOff + 1] << 8));
                            bool risingGate = gate0 && !prevGate;
                            prevGate = gate0;

                            if (!risingGate || freq0 == 0 || (ctrl0 & 0xF0) == 0)
                                continue;

                            Interlocked.Increment(ref notesTotal);
                            byte ad0 = frames[f][vOff + 5];
                            byte sr0 = frames[f][vOff + 6];
                            ushort pw0 = (ushort)(frames[f][vOff + 2] | ((frames[f][vOff + 3] & 0x0F) << 8));
                            if (pw0 < 0x0080 && (ctrl0 & 0x40) != 0)
                            {
                                Interlocked.Increment(ref notePwExtremeLow);
                                exampleByPattern.TryAdd("pw_low", relName);
                            }
                            else if (pw0 > 0x08C0 && (ctrl0 & 0x40) != 0)
                            {
                                Interlocked.Increment(ref notePwExtremeHigh);
                                exampleByPattern.TryAdd("pw_high", relName);
                            }

                            int prevSt = 0;
                            byte prevCtrl = ctrl0;
                            int wtDistinctRows = 1;
                            ushort prevPw = pw0;
                            int prevPwDir = 0;
                            int pwDirChanges = 0;
                            bool hasHardPwJump = false;
                            bool hasTestReset = false;
                            bool hasGateOffTail = false;
                            bool hasAdsrChange = false;
                            bool hasFastNegDrop = false;
                            bool hasFastWideArp = false;
                            bool hasFastSlide = false;
                            var posArpSet = new HashSet<int>();

                            byte resFilt0 = frames[f][0x17];
                            bool fltOn0 = (resFilt0 & (1 << v)) != 0 && (frames[f][0x18] & 0x70) != 0;
                            byte fltMode0 = (byte)(frames[f][0x18] & 0x70);
                            int prevCut = frames[f][0x16];
                            int prevRes = (resFilt0 >> 4) & 0x0F;
                            int prevFltDir = 0;
                            int fltDirChanges = 0;
                            bool fltModeSwitch = false;
                            bool fltResMod = false;

                            if (fltOn0)
                            {
                                songFltModes.Add(fltMode0);
                                if (prevCut < 0x0C)
                                {
                                    Interlocked.Increment(ref noteFilterCutoffLow);
                                    exampleByPattern.TryAdd("flt_low_cutoff", relName);
                                }
                            }

                            double modRatio0 = 0;
                            bool hasSyncOrRm = (ctrl0 & 0x06) != 0;
                            bool dynModRatio = false;
                            if (hasSyncOrRm)
                            {
                                ushort mf0 = (ushort)(frames[f][modOff] | (frames[f][modOff + 1] << 8));
                                if (mf0 > 0) modRatio0 = mf0 / (double)freq0;
                            }

                            int gateOffTailStart = -1;
                            for (int k = 0; k < 120 && (f + k) < frames.Count; k++)
                            {
                                byte[] fr = frames[f + k];
                                byte ck = fr[vOff + 4];
                                songCtrls.Add(ck);
                                if ((ck & 0x06) != 0) hasSyncOrRm = true;
                                if (k > 0 && (ck & 0x08) != 0) hasTestReset = true;

                                if (k > 0 && (ck & 0x01) == 0)
                                {
                                    if (gateOffTailStart < 0) gateOffTailStart = k;
                                    if ((ck & 0xF0) != 0 && k - gateOffTailStart <= 4)
                                        hasGateOffTail = true;
                                    if (k - gateOffTailStart > 6) break;
                                    continue;
                                }
                                if (gateOffTailStart >= 0) break;

                                if (fr[vOff + 5] != ad0 || fr[vOff + 6] != sr0)
                                    hasAdsrChange = true;

                                ushort fk = (ushort)(fr[vOff] | (fr[vOff + 1] << 8));
                                if (fk > 0)
                                {
                                    double ratio = fk / (double)freq0;
                                    int st = (int)Math.Round(12.0 * Math.Log2(ratio));
                                    if (k > 0 && (ck != prevCtrl || st != prevSt))
                                        wtDistinctRows++;
                                    if (k <= 6)
                                    {
                                        if (st < -1) hasFastNegDrop = true;
                                        if (st > 12) hasFastWideArp = true;
                                    }
                                    if (k <= 12)
                                    {
                                        if (st > 0 && st <= 48) posArpSet.Add(st);
                                        if (k > 0 && st == prevSt && Math.Abs(fk - (frames[f + k - 1][vOff] | (frames[f + k - 1][vOff + 1] << 8))) is >= 2 and <= 30)
                                            hasFastSlide = true;
                                    }
                                    prevSt = st;
                                    prevCtrl = ck;

                                    if (hasSyncOrRm && modRatio0 > 0)
                                    {
                                        ushort mfk = (ushort)(fr[modOff] | (fr[modOff + 1] << 8));
                                        if (mfk > 0)
                                        {
                                            double mr = mfk / (double)fk;
                                            if (Math.Abs(mr - modRatio0) > 0.08 * modRatio0)
                                                dynModRatio = true;
                                        }
                                    }
                                }

                                ushort pwk = (ushort)(fr[vOff + 2] | ((fr[vOff + 3] & 0x0F) << 8));
                                int dpw = pwk - prevPw;
                                if (Math.Abs(dpw) >= 256) hasHardPwJump = true;
                                int pwDir = dpw > 4 ? 1 : (dpw < -4 ? -1 : 0);
                                if (pwDir != 0)
                                {
                                    if (prevPwDir != 0 && pwDir != prevPwDir) pwDirChanges++;
                                    prevPwDir = pwDir;
                                }
                                prevPw = pwk;

                                if (fltOn0 && (fr[0x17] & (1 << v)) != 0)
                                {
                                    byte fm = (byte)(fr[0x18] & 0x70);
                                    if (fm != 0 && fm != fltMode0) fltModeSwitch = true;
                                    int cut = fr[0x16];
                                    int dcut = cut - prevCut;
                                    int fdir = dcut > 2 ? 1 : (dcut < -2 ? -1 : 0);
                                    if (fdir != 0)
                                    {
                                        if (prevFltDir != 0 && fdir != prevFltDir) fltDirChanges++;
                                        prevFltDir = fdir;
                                    }
                                    prevCut = cut;
                                    int res = (fr[0x17] >> 4) & 0x0F;
                                    if (res != prevRes) fltResMod = true;
                                }
                            }

                            if (hasFastNegDrop) { Interlocked.Increment(ref noteFastNegDrop); exampleByPattern.TryAdd("neg_drop", relName); }
                            if (posArpSet.Count >= 3) { Interlocked.Increment(ref notePosArp3Plus); exampleByPattern.TryAdd("arp3plus", relName); }
                            if (hasFastWideArp) { Interlocked.Increment(ref noteFastWideArp); exampleByPattern.TryAdd("wide_jump", relName); }
                            if (wtDistinctRows > 16) { Interlocked.Increment(ref noteOver16WtRows); exampleByPattern.TryAdd("over16_wt", relName); }
                            if (pwDirChanges >= 2) { Interlocked.Increment(ref noteMultiStagePw); exampleByPattern.TryAdd("multi_pw", relName); }
                            if (hasHardPwJump) { Interlocked.Increment(ref noteHardPwJump); exampleByPattern.TryAdd("hard_pw", relName); }
                            if (fltDirChanges >= 2) { Interlocked.Increment(ref noteMultiStageFilter); exampleByPattern.TryAdd("multi_flt", relName); }
                            if (fltModeSwitch) { Interlocked.Increment(ref noteFilterModeSwitch); exampleByPattern.TryAdd("flt_mode_sw", relName); }
                            if (fltResMod) { Interlocked.Increment(ref noteFilterResMod); exampleByPattern.TryAdd("flt_res_mod", relName); }
                            if (hasTestReset) { Interlocked.Increment(ref noteTestBitReset); exampleByPattern.TryAdd("test_reset", relName); }
                            if (hasGateOffTail) { Interlocked.Increment(ref noteGateOffWaveTail); exampleByPattern.TryAdd("gate_off_tail", relName); }
                            if (hasAdsrChange) { Interlocked.Increment(ref noteAdsrMidChange); exampleByPattern.TryAdd("adsr_mid", relName); }
                            if (hasFastSlide) { Interlocked.Increment(ref noteFastPitchSlide); exampleByPattern.TryAdd("slide", relName); }
                            if (hasSyncOrRm)
                            {
                                if (dynModRatio) { Interlocked.Increment(ref noteDynamicModRatio); exampleByPattern.TryAdd("dyn_mod_ratio", relName); }
                                else Interlocked.Increment(ref noteFixedModRatio);
                            }
                        }
                    }
                }

                if (songOkAny) Interlocked.Increment(ref songsOk);
                if (songHasDigiVol) Interlocked.Increment(ref songsWithDigiVolMod);
                foreach (byte c in songCtrls)
                    ctrlSongCounts.AddOrUpdate(c, 1, (_, n) => n + 1);
                foreach (byte m in songFltModes)
                    filterModeSongCounts.AddOrUpdate(m, 1, (_, n) => n + 1);

                return tracer;
            },
            _ => { });

        sw.Stop();
        Console.WriteLine($"[hvsc-audit] Done in {sw.Elapsed.TotalSeconds:F1}s | SongsOK={songsOk}/{targetSids.Count} | Subtunes={subtunesOk} | Notes={notesTotal} | DigiVolSongs={songsWithDigiVolMod}");
        Console.WriteLine("=== TOP CTRL BYTES (by song count) ===");
        foreach (var kv in ctrlSongCounts.OrderByDescending(x => x.Value).Take(32))
            Console.WriteLine($"  0x{kv.Key:X2} : {kv.Value,5} songs");

        Console.WriteLine("=== FILTER MODES (by song count) ===");
        foreach (var kv in filterModeSongCounts.OrderByDescending(x => x.Value))
            Console.WriteLine($"  0x{kv.Key:X2} : {kv.Value,5} songs");

        Console.WriteLine("=== NOTE-LEVEL PATTERNS ===");
        void Show(string label, int count, string key)
        {
            exampleByPattern.TryGetValue(key, out var ex);
            Console.WriteLine($"  {label,-32}: {count,7} ({100.0 * count / Math.Max(1, notesTotal):F2}%)  ex={ex ?? "-"}");
        }
        Show("Fast neg drop (<=6f, <-1 st)", noteFastNegDrop, "neg_drop");
        Show("3+ step pos arp (<=12f)", notePosArp3Plus, "arp3plus");
        Show("Fast wide jump (<=6f, >+12 st)", noteFastWideArp, "wide_jump");
        Show("Fast pitch slide (<=12f)", noteFastPitchSlide, "slide");
        Show(">16 WT state rows in 1 note", noteOver16WtRows, "over16_wt");
        Show("Multi-stage/LFO PW (>=2 dir)", noteMultiStagePw, "multi_pw");
        Show("Hard PW jump (>=256/frame)", noteHardPwJump, "hard_pw");
        Show("Extreme low PW (<0x0080)", notePwExtremeLow, "pw_low");
        Show("Extreme high PW (>0x08C0)", notePwExtremeHigh, "pw_high");
        Show("Multi-stage Filter (>=2 dir)", noteMultiStageFilter, "multi_flt");
        Show("Mid-note Filter mode switch", noteFilterModeSwitch, "flt_mode_sw");
        Show("Mid-note Filter res change", noteFilterResMod, "flt_res_mod");
        Show("Extreme low Cutoff (<0x0C)", noteFilterCutoffLow, "flt_low_cutoff");
        Show("Test-bit reset mid-note (0x08)", noteTestBitReset, "test_reset");
        Show("Gate-off wave tail", noteGateOffWaveTail, "gate_off_tail");
        Show("Mid-note ADSR change", noteAdsrMidChange, "adsr_mid");
        Show("Sync/RM fixed mod ratio", noteFixedModRatio, "fixed_mod");
        Show("Sync/RM dynamic mod sweep", noteDynamicModRatio, "dyn_mod_ratio");
        return 0;
    }
}
