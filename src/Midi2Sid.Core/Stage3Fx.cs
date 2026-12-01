namespace Midi2Sid.Core;

public sealed class ChannelAudibilityMap
{
    private readonly double[][] _envDb;
    private readonly bool[][] _gateOn;
    private readonly int[][] _pitchArr;
    private readonly bool[][] _isNoise;
    private readonly int _numCh;
    private readonly int _totalRows;
    private readonly double _marginDb;
    private readonly double _absCapDb;
    private readonly double _silenceFloorDb;

    public string Mode { get; }

    public ChannelAudibilityMap(
        double[][] envDb,
        bool[][] gateOn,
        int[][] pitchArr,
        bool[][] isNoise,
        int totalRows,
        string audibilityMode = "conservative")
    {
        _envDb = envDb;
        _gateOn = gateOn;
        _pitchArr = pitchArr;
        _isNoise = isNoise;
        _numCh = envDb.Length;
        _totalRows = totalRows;
        Mode = string.Equals(audibilityMode, "relaxed", StringComparison.OrdinalIgnoreCase) ? "relaxed" : "conservative";
        _marginDb = Mode == "relaxed" ? 18.0 : 24.0;
        _absCapDb = Mode == "relaxed" ? -24.0 : -30.0;
        _silenceFloorDb = Mode == "relaxed" ? -34.0 : -42.0;
    }

    private static double MidiToBark(int midiPitch)
    {
        double f = 440.0 * Math.Pow(2.0, (midiPitch - 69.0) / 12.0);
        return 13.0 * Math.Atan(0.00076 * f) + 3.5 * Math.Atan(Math.Pow(f / 7500.0, 2.0));
    }

    public bool IsMasked(
        int vIdx,
        int rowIdx,
        double? extraMaskDb = null,
        int? extraMaskPitch = null,
        bool extraMaskNoise = false)
    {
        if (rowIdx < 0 || rowIdx >= _totalRows)
            return true;
        if (_gateOn[vIdx][rowIdx])
            return false;
        double tailDb = _envDb[vIdx][rowIdx];
        if (tailDb <= _silenceFloorDb)
            return true;

        double vBark = MidiToBark(_pitchArr[vIdx][rowIdx]);
        double maskPow = 0.0;
        bool otherActive = false;

        void AccumMasker(double mDb, int mPitch, bool mNoise)
        {
            if (mDb <= -28.0)
                return;
            otherActive = true;
            double spreadAtten;
            if (mNoise)
            {
                spreadAtten = 4.0;
            }
            else
            {
                double dBark = vBark - MidiToBark(mPitch);
                if (Math.Abs(dBark) <= 2.0)
                    spreadAtten = 0.0;
                else if (dBark > 2.0)
                    spreadAtten = 8.0 * (dBark - 2.0);
                else
                    spreadAtten = 24.0 * (-dBark - 2.0);
            }
            double effDb = mDb - spreadAtten;
            if (effDb > -60.0)
                maskPow += Math.Pow(10.0, effDb / 10.0);
        }

        for (int o = 0; o < _numCh; o++)
        {
            if (o == vIdx)
                continue;
            double oDb = _envDb[o][rowIdx];
            if (rowIdx > 0 && _envDb[o][rowIdx - 1] - 6.0 > oDb)
                oDb = _envDb[o][rowIdx - 1] - 6.0;
            if (_gateOn[o][rowIdx] || oDb > -24.0)
                AccumMasker(oDb, _pitchArr[o][rowIdx], _isNoise[o][rowIdx]);
        }

        if (extraMaskDb is { } exDb && extraMaskPitch is { } exPitch)
            AccumMasker(exDb, exPitch, extraMaskNoise);

        if (!otherActive)
            return tailDb <= _silenceFloorDb;

        double effMaskDb = 10.0 * Math.Log10(Math.Max(1e-6, maskPow));
        return tailDb <= Math.Min(effMaskDb - _marginDb, _absCapDb);
    }
}

public static class Stage3Fx
{
    public static readonly double[] SidRelSecTable =
    [
        0.006, 0.024, 0.048, 0.072, 0.114, 0.168, 0.204, 0.240,
        0.300, 0.750, 1.500, 2.400, 3.000, 9.000, 15.000, 24.000
    ];

    public static readonly HashSet<byte> RingmodLocalBlockingFx = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06];
    public static readonly HashSet<byte> RingmodGlobalSafeFx = [0x00, 0x0A, 0x0D, 0x0E, 0x0F];
    public static readonly HashSet<int> RingmodFusedSkipInsts = [36, 37, 38, 48, 49, 69, 71];

    public const int Gt2MaxPatternNoteIdx = 92;
    public const int Gt2MaxInstruments = 63;
    public const int Gt2MaxWtblSafeRows = 250;

    public const byte RingmodSilentAd = 0x00;
    public const byte RingmodSilentSr = 0x00;
    public const byte RingmodSilentGt = 0x81;
    public const byte RingmodSilentFw = 0x08;
    public const byte RingmodSilentWave = 0x10;
    public const byte RingmodCarrierWave = 0x15;
    public const byte RingmodHybridWave = 0x55;
    public const byte RingmodHumWave = 0x11;

    public sealed record RingmodProfile(
        string ProfileKey,
        int ModSemitones,
        double MalletPingSec,
        byte CarrierWave,
        int Pw12,
        double MinDurSec);

    public static readonly Dictionary<int, RingmodProfile> RingmodBellProfiles = new()
    {
        [14] = new("tubular_8580", 12, 0.0, RingmodHybridWave, 0x0580, 0.0),
        [8] = new("glock19", 19, 0.0, RingmodCarrierWave, 0, 0.0),
        [9] = new("glock19", 19, 0.0, RingmodCarrierWave, 0, 0.0),
        [112] = new("glock19", 19, 0.0, RingmodCarrierWave, 0, 0.0),
        [GmPrograms.PercHighBell] = new("glock19", 19, 0.0, RingmodCarrierWave, 0, 0.0),
        [113] = new("metal", 12, 0.0, RingmodCarrierWave, 0, 0.0),
        [114] = new("metal", 12, 0.0, RingmodCarrierWave, 0, 0.0),
    };

    public static readonly Dictionary<int, RingmodProfile> RingmodPresetHarmonicProfiles = new()
    {
        [19] = new("organ_plenum", 12, 0.0, RingmodHybridWave, 0x0400, 0.25),
        [20] = new("organ_plenum", 12, 0.0, RingmodHybridWave, 0x0400, 0.25),
    };

    private static readonly double[] SidRatePeriods =
    [
        9.0, 32.0, 63.0, 95.0, 149.0, 220.0, 267.0, 313.0,
        392.0, 977.0, 1954.0, 3126.0, 3907.0, 11720.0, 19532.0, 31251.0
    ];

    private static bool GetExtraBool(QuantizedEvent ev, string key) =>
        ev.Extra.TryGetValue(key, out object? val) && val is true;

    public static List<(byte W, byte R)> BuildRingmodCarrierWtRows(
        double malletPingSec = 0.0,
        double effFps = GmPrograms.PalFps,
        byte carrierWave = RingmodCarrierWave,
        bool noiseAttack = false)
    {
        var rows = new List<(byte W, byte R)>();
        if (noiseAttack)
        {
            rows.Add((0x81, 0xCA));
            rows.Add((carrierWave, 0x00));
            return rows;
        }
        if (malletPingSec > 0.0)
        {
            int pingFrames = Math.Max(1, PyMath.RoundToInt(malletPingSec * effFps));
            rows.Add((carrierWave, 0x0C));
            int rem = pingFrames - 1;
            while (rem >= 2)
            {
                int dW = Math.Min(0x0F, rem - 1);
                rows.Add(((byte)dW, 0x80));
                rem -= (dW + 1);
            }
            if (rem == 1)
                rows.Add((carrierWave, 0x80));
        }
        rows.Add((carrierWave, 0x00));
        return rows;
    }

    public static ChannelAudibilityMap ComputeChannelAudibilityMap(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chInstAt,
        int totalRows,
        IReadOnlyList<InstrumentDef> instruments,
        SongTables? tables = null,
        double secPerRow = 0.08,
        string audibilityMode = "conservative")
    {
        _ = chInstAt;
        int numCh = chRows.Length;
        double effSpr = Math.Max(0.02, secPerRow > 0.0 ? secPerRow : 0.08);
        var envDb = new double[numCh][];
        var gateOnArr = new bool[numCh][];
        var pitchArr = new int[numCh][];
        var noiseArr = new bool[numCh][];

        for (int c = 0; c < numCh; c++)
        {
            envDb[c] = new double[totalRows];
            Array.Fill(envDb[c], -96.0);
            gateOnArr[c] = new bool[totalRows];
            pitchArr[c] = new int[totalRows];
            Array.Fill(pitchArr[c], 60);
            noiseArr[c] = new bool[totalRows];
        }

        double cyclesPerRow = effSpr * 985248.4;

        double StepSidExpCounter(double cnt, int rateIdx, double targetFloor = 0.0)
        {
            double remCyc = cyclesPerRow;
            double period = SidRatePeriods[Math.Min(15, Math.Max(0, rateIdx))];
            while (remCyc > 0.0 && cnt > targetFloor)
            {
                double divS, nextThr;
                if (cnt > 93.0) { divS = 1.0; nextThr = Math.Max(targetFloor, 93.0); }
                else if (cnt > 54.0) { divS = 2.0; nextThr = Math.Max(targetFloor, 54.0); }
                else if (cnt > 26.0) { divS = 4.0; nextThr = Math.Max(targetFloor, 26.0); }
                else if (cnt > 14.0) { divS = 8.0; nextThr = Math.Max(targetFloor, 14.0); }
                else if (cnt > 6.0) { divS = 16.0; nextThr = Math.Max(targetFloor, 6.0); }
                else { divS = 30.0; nextThr = targetFloor; }

                double cycPerStep = period * divS;
                double maxSteps = cnt - nextThr;
                double cycNeeded = maxSteps * cycPerStep;
                if (remCyc >= cycNeeded)
                {
                    cnt = nextThr;
                    remCyc -= cycNeeded;
                }
                else
                {
                    cnt -= remCyc / cycPerStep;
                    remCyc = 0.0;
                }
            }
            return cnt;
        }

        var wtL = tables?.WtL;
        var noiseInstCache = new Dictionary<int, bool>();
        bool InstIsNoise(int insId)
        {
            if (noiseInstCache.TryGetValue(insId, out bool cached))
                return cached;
            bool resN = GmPrograms.PercussionTransientInsts.Contains(insId) ||
                        (insId >= 1 && insId <= instruments.Count && instruments[insId - 1].IsAutotunedPerc);
            if (!resN && wtL is not null && insId >= 1 && insId <= instruments.Count)
            {
                int wp = instruments[insId - 1].WtPtr;
                if (wp >= 1 && wp <= wtL.Count && (wtL[wp - 1] & 0xF0) == 0x80)
                    resN = true;
            }
            noiseInstCache[insId] = resN;
            return resN;
        }

        for (int ch = 0; ch < numCh; ch++)
        {
            double counter = 0.0;
            int curS = 15;
            int curR = 8;
            int curD = 8;
            double curDyn = 0.0;
            bool gateOn = false;
            int curPitch = 60;
            bool curNoise = false;
            int noteR1 = 0;

            for (int r = 0; r < totalRows; r++)
            {
                var row = chRows[ch][r];
                var ev = chActiveEv[ch][r];
                byte nB = row.Note;
                byte insId = row.Inst;
                byte cmd = row.Cmd;
                byte cdata = row.Data;

                if (nB >= 0x60 && nB <= 0xBC && insId > 0)
                {
                    if (ev is not null && GetExtraBool(ev, "is_ringmod_mod"))
                    {
                        counter = 0.0;
                        curDyn = 0.0;
                        gateOn = false;
                    }
                    else
                    {
                        if (insId >= 1 && insId <= instruments.Count)
                        {
                            var insDef = instruments[insId - 1];
                            curS = insDef.BaseS;
                            curR = insDef.BaseR;
                            curD = insDef.Ad & 0x0F;
                        }
                        else
                        {
                            curS = 15;
                            curR = 8;
                            curD = 8;
                        }
                        if (cmd == 0x06)
                        {
                            curS = (cdata >> 4) & 0x0F;
                            curR = cdata & 0x0F;
                        }
                        curDyn = ev is not null ? ev.Dyn : 0.85;
                        counter = 255.0;
                        gateOn = true;
                        curPitch = (nB - 0x60) + 12;
                        curNoise = InstIsNoise(insId);
                        noteR1 = ev is not null ? ev.R1 : (r + 1);
                    }
                }
                else
                {
                    if (cmd == 0x06)
                    {
                        curS = (cdata >> 4) & 0x0F;
                        curR = cdata & 0x0F;
                    }
                    if (nB == 0xBE || (gateOn && ev is null && r >= noteR1))
                        gateOn = false;
                }

                if (gateOn)
                {
                    double susTarget = curS * 17.0;
                    if (counter > susTarget)
                        counter = StepSidExpCounter(counter, curD, susTarget);
                }
                else
                {
                    if (counter > 2.0)
                    {
                        counter = StepSidExpCounter(counter, curR, 0.0);
                        if (counter <= 2.0)
                            counter = 0.0;
                    }
                }

                gateOnArr[ch][r] = gateOn;
                pitchArr[ch][r] = curPitch;
                noiseArr[ch][r] = curNoise;
                envDb[ch][r] = (counter <= 2.0 || curDyn <= 1e-4)
                    ? -96.0
                    : 20.0 * Math.Log10(Math.Max(1e-5, (counter / 255.0) * curDyn));
            }
        }

        return new ChannelAudibilityMap(envDb, gateOnArr, pitchArr, noiseArr, totalRows, audibilityMode);
    }

    private sealed record RingmodCandidate(
        int R,
        int OrigCh,
        int TargetCh,
        int TargetModV,
        int SrcInst,
        string ProfileKey,
        double MalletPingSec,
        byte CWave,
        int Pw12,
        bool NoiseAtt,
        byte CarrierGtNote,
        byte ModGtNote,
        int NoteR1,
        int REnd,
        bool IsPresetHarm);

    public static int ApplyRingmodBells(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chInstAt,
        int totalRows,
        List<InstrumentDef> instruments,
        Dictionary<int, int> instMaxWtRel,
        SongTables? tables,
        double secPerRow = 0.08,
        int multispeed = 1,
        bool[][]? chTailRing = null,
        IReadOnlyDictionary<(int Ch, int Row), PercPlacedMeta>? percPlacedMeta = null,
        string sidModel = "8580",
        bool autotune = false,
        ChannelAudibilityMap? audibilityMap = null)
    {
        if (totalRows <= 0 || tables is null)
            return 0;

        var wtL = tables.WtL;
        var wtR = tables.WtR;
        bool is8580 = string.Equals(sidModel, "8580", StringComparison.Ordinal);
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double effFps = GmPrograms.PalFps * msScale;
        double effSpr = Math.Max(0.02, secPerRow > 0.0 ? secPerRow : 0.08);
        int maxRelLookback = Math.Max(2, Math.Min(16, PyMath.RoundToInt(0.80 / effSpr)));

        var activeProfiles = new Dictionary<int, RingmodProfile>(RingmodBellProfiles);
        if (!autotune && is8580)
        {
            foreach (var kv in RingmodPresetHarmonicProfiles)
                activeProfiles[kv.Key] = kv.Value;
        }

        var eligibleSilentProgs = new HashSet<int>(activeProfiles.Keys);
        if (is8580 && multispeed >= 2)
            eligibleSilentProgs.Add(GmPrograms.PercCymbal);

        (int? Prog, int R1) ResolveRingmodEvent(int chIdx, int rowIdx)
        {
            var ev = chActiveEv[chIdx][rowIdx];
            if (ev is not null && !GetExtraBool(ev, "is_reverb_echo") && !GetExtraBool(ev, "is_ringmod_mod"))
            {
                if (eligibleSilentProgs.Contains(ev.Prog))
                    return (ev.Prog, Math.Min(totalRows, ev.R1));
                if (ev.Progs.Count > 0)
                {
                    int? hit = null;
                    foreach (int p in ev.Progs)
                    {
                        if (eligibleSilentProgs.Contains(p) && (hit is null || p < hit.Value))
                            hit = p;
                    }
                    if (hit is not null)
                        return (hit.Value, Math.Min(totalRows, ev.R1));
                }
            }
            if (percPlacedMeta is not null && percPlacedMeta.TryGetValue((chIdx, rowIdx), out var meta))
            {
                if (eligibleSilentProgs.Contains(meta.Prog))
                    return (meta.Prog, Math.Min(totalRows, meta.R1));
                if (meta.GmDrumNote is (53 or 56 or 67 or 68 or 80 or 81) &&
                    eligibleSilentProgs.Contains(GmPrograms.PercHighBell))
                    return (GmPrograms.PercHighBell, Math.Min(totalRows, meta.R1));
            }
            return (null, 0);
        }

        var candidates = new List<RingmodCandidate>();
        var plannedModOwner = new Dictionary<(int V, int K), int>();
        var harmonicTotalCounts = new Dictionary<(int Ch, int Inst), int>();
        var harmonicFreeCounts = new Dictionary<(int Ch, int Inst), int>();

        bool IsVoiceFreeForRingmod(
            int vIdx, int spanR0, int spanR1, int ownerCh,
            double carrierDyn = 0.85, int carrierPitch = 60, bool carrierNoise = false)
        {
            if (audibilityMap is not null)
            {
                double cDb = 20.0 * Math.Log10(Math.Max(1e-4, carrierDyn));
                if (!audibilityMap.IsMasked(vIdx, spanR0, cDb, carrierPitch, carrierNoise))
                    return false;
            }
            else
            {
                int stopK = Math.Max(-1, spanR0 - maxRelLookback - 1);
                for (int kPrev = spanR0 - 1; kPrev > stopK; kPrev--)
                {
                    var evPrev = chActiveEv[vIdx][kPrev];
                    byte prevNote = chRows[vIdx][kPrev].Note;
                    bool isNoteRow = prevNote >= 0x60 && prevNote <= 0xBC && !plannedModOwner.ContainsKey((vIdx, kPrev));
                    if ((evPrev is not null && !GetExtraBool(evPrev, "is_ringmod_mod")) || isNoteRow)
                    {
                        int prevIns = (evPrev is not null ? chInstAt[vIdx][kPrev] : 0);
                        if (prevIns == 0) prevIns = chRows[vIdx][kPrev].Inst;
                        int prevR = 8, prevS = 15;
                        if (prevIns >= 1 && prevIns <= instruments.Count)
                        {
                            prevR = instruments[prevIns - 1].BaseR;
                            prevS = instruments[prevIns - 1].BaseS;
                        }
                        double prevDyn = evPrev is not null ? evPrev.Dyn : 0.85;
                        int relStart = kPrev + 1;
                        if (evPrev is not null)
                            relStart = Math.Min(spanR0, Math.Max(relStart, evPrev.R1));
                        double tRelSec = Math.Max(0.0, (spanR0 - relStart) * effSpr);
                        double rSec = Math.Max(0.006, SidRelSecTable[Math.Min(15, prevR)]);
                        double envTail = ((prevS <= 0 && tRelSec >= 0.02) || tRelSec >= rSec)
                            ? 0.0
                            : (Math.Max(0.5, prevS) / 15.0) * prevDyn * Math.Exp(-3.0 * tRelSec / rSec);
                        if (20.0 * Math.Log10(Math.Max(1e-4, envTail)) > -30.0)
                            return false;
                        break;
                    }
                }
            }

            double cDb2 = 20.0 * Math.Log10(Math.Max(1e-4, carrierDyn));
            for (int k = spanR0; k < spanR1; k++)
            {
                if (chActiveEv[vIdx][k] is not null)
                    return false;
                if (chTailRing is not null && chTailRing[vIdx][k])
                {
                    if (audibilityMap is null || !audibilityMap.IsMasked(vIdx, k, cDb2, carrierPitch, carrierNoise))
                        return false;
                }
                if (plannedModOwner.TryGetValue((vIdx, k), out int owner) && owner != ownerCh)
                    return false;
                var rowV = chRows[vIdx][k];
                if ((rowV.Note >= 0x60 && rowV.Note <= 0xBC) || rowV.Note is 0xBE or 0xBF || rowV.Inst != 0)
                    return false;
                if (k == spanR0 && !RingmodGlobalSafeFx.Contains(rowV.Cmd))
                    return false;
                if (k > spanR0 && RingmodLocalBlockingFx.Contains(rowV.Cmd))
                    return false;
            }
            return true;
        }

        int numCh = chRows.Length;
        for (int r = 0; r < totalRows; r++)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                var rowC = chRows[ch][r];
                if (rowC.Note < 0x60 || rowC.Note > 0xBC || rowC.Inst <= 0)
                    continue;
                if (rowC.Cmd == 0x03)
                    continue;

                var (bellProg, noteR1) = ResolveRingmodEvent(ch, r);
                int srcInst = rowC.Inst;
                if (srcInst < 1 || srcInst > instruments.Count)
                    continue;
                var srcDef = instruments[srcInst - 1];
                var atRmVar = srcDef.AutotuneRmVariant;
                if (bellProg is null && atRmVar is null)
                    continue;

                if (noteR1 <= r)
                {
                    noteR1 = chActiveEv[ch][r] is { } activeEv
                        ? Math.Min(totalRows, activeEv.R1)
                        : Math.Min(totalRows, r + 2);
                }
                if (noteR1 <= r)
                    continue;

                if (srcDef.IsChord || srcDef.IsRingmodCarrier || srcDef.IsRingmodModulator ||
                    RingmodFusedSkipInsts.Contains(srcInst))
                    continue;

                bool isPresetHarm = bellProg is { } bp && RingmodPresetHarmonicProfiles.ContainsKey(bp);
                if (isPresetHarm)
                    harmonicTotalCounts[(ch, srcInst)] = harmonicTotalCounts.GetValueOrDefault((ch, srcInst)) + 1;

                int modV = DualSid.RingmodModulatorOf(ch);
                int rEnd = Math.Min(totalRows, Math.Max(noteR1, r + 2));
                for (int kNext = r + 1; kNext < rEnd; kNext++)
                {
                    if (chRows[ch][kNext].Note >= 0x60 && chRows[ch][kNext].Note <= 0xBC)
                    {
                        rEnd = kNext;
                        break;
                    }
                }

                double cDyn = chActiveEv[ch][r]?.Dyn ?? 0.85;
                int cPitch = (rowC.Note - 0x60) + 12;
                bool cNoise = bellProg == GmPrograms.PercCymbal;
                int targetCh = ch;
                int targetModV = modV;

                if (!IsVoiceFreeForRingmod(modV, r, rEnd, ch, cDyn, cPitch, cNoise))
                {
                    int otherV = DualSid.RingmodOtherVoiceOf(ch);
                    bool chCleanForMod = true;
                    for (int k = r; k < rEnd; k++)
                    {
                        if (plannedModOwner.ContainsKey((ch, k)))
                        {
                            chCleanForMod = false;
                            break;
                        }
                        if (k > r && (chRows[ch][k].Note is 0xBE or 0xBF || RingmodLocalBlockingFx.Contains(chRows[ch][k].Cmd)))
                        {
                            chCleanForMod = false;
                            break;
                        }
                    }
                    if (chCleanForMod && IsVoiceFreeForRingmod(otherV, r, rEnd, otherV, cDyn, cPitch, cNoise))
                    {
                        targetCh = otherV;
                        targetModV = ch;
                    }
                    else
                    {
                        continue;
                    }
                }

                string profileKey;
                int modSemitones;
                double malletPingSec;
                byte cWave;
                int pw12;
                bool noiseAtt;

                if (atRmVar is not null)
                {
                    cWave = atRmVar.Wave;
                    modSemitones = atRmVar.ModSemitones;
                    pw12 = atRmVar.Pw12;
                    malletPingSec = atRmVar.MalletPingSec;
                    noiseAtt = false;
                    profileKey = $"at_rm_{cWave:x2}_{modSemitones:+0;-0;+0}_{pw12:x3}_{PyMath.RoundToInt(malletPingSec * 1000)}";
                    if (cWave == RingmodHybridWave && !is8580)
                    {
                        cWave = RingmodCarrierWave;
                        pw12 = 0;
                        profileKey += "_6581";
                    }
                }
                else if (bellProg == GmPrograms.PercCymbal)
                {
                    profileKey = "cymbal_rm";
                    modSemitones = 15;
                    malletPingSec = 0.0;
                    cWave = RingmodHybridWave;
                    pw12 = 0x0380;
                    noiseAtt = true;
                }
                else if (bellProg is { } bp2 && activeProfiles.TryGetValue(bp2, out var prof))
                {
                    profileKey = prof.ProfileKey;
                    modSemitones = prof.ModSemitones;
                    malletPingSec = prof.MalletPingSec;
                    cWave = prof.CarrierWave;
                    pw12 = prof.Pw12;
                    noiseAtt = false;
                    if ((noteR1 - r) * effSpr < prof.MinDurSec)
                        continue;
                    if (cWave == RingmodHybridWave && !is8580)
                    {
                        cWave = RingmodCarrierWave;
                        pw12 = 0;
                        profileKey += "_6581";
                    }
                }
                else
                {
                    continue;
                }

                if (isPresetHarm)
                    harmonicFreeCounts[(ch, srcInst)] = harmonicFreeCounts.GetValueOrDefault((ch, srcInst)) + 1;

                int carrierIdx = rowC.Note - 0x60;
                if (modSemitones < 0 && carrierIdx < Math.Abs(modSemitones))
                    continue;
                int maxRel = malletPingSec > 0.0 ? 12 : 0;
                while (carrierIdx >= 12 && carrierIdx + maxRel > 95)
                    carrierIdx -= 12;
                byte carrierGtNote = (byte)(0x60 + carrierIdx);
                int modIdx = carrierIdx + modSemitones;
                while (modIdx > Gt2MaxPatternNoteIdx)
                    modIdx -= 12;
                modIdx = PyMath.Clamp(modIdx, 0, Gt2MaxPatternNoteIdx);
                byte modGtNote = (byte)(0x60 + modIdx);

                candidates.Add(new RingmodCandidate(
                    r, ch, targetCh, targetModV, srcInst, profileKey, malletPingSec,
                    cWave, pw12, noiseAtt, carrierGtNote, modGtNote, noteR1, rEnd, isPresetHarm));

                for (int k = r; k < noteR1; k++)
                {
                    plannedModOwner[(targetModV, k)] = targetCh;
                    if (targetCh != ch)
                        plannedModOwner[(targetCh, k)] = targetCh;
                }
            }
        }

        if (harmonicTotalCounts.Count > 0)
        {
            candidates = candidates
                .Where(c => !c.IsPresetHarm ||
                    (harmonicFreeCounts.GetValueOrDefault((c.OrigCh, c.SrcInst)) /
                     (double)Math.Max(1, harmonicTotalCounts.GetValueOrDefault((c.OrigCh, c.SrcInst), 1)) >= 0.80))
                .ToList();
        }

        if (candidates.Count == 0)
            return 0;

        var usedInstsNow = new HashSet<int>();
        for (int c = 0; c < numCh; c++)
        {
            for (int rk = 0; rk < totalRows; rk++)
            {
                if (chRows[c][rk].Inst > 0)
                    usedInstsNow.Add(chRows[c][rk].Inst);
            }
        }

        if (usedInstsNow.Count + 2 > Gt2MaxInstruments || wtL.Count + 6 > Gt2MaxWtblSafeRows)
            return 0;

        int AppendWt(IEnumerable<(byte W, byte R)> rows)
        {
            int startPtr = wtL.Count + 1;
            foreach (var (lw, rw) in rows)
            {
                wtL.Add(lw);
                wtR.Add(rw);
            }
            wtL.Add(0xFF);
            wtR.Add(0x00);
            return startPtr;
        }

        int AllocPw(int pwVal)
        {
            if (pwVal <= 0)
                return 0;
            var ptL = tables.PtL;
            var ptR = tables.PtR;
            if (ptL.Count + 3 > 250)
                return 0;
            int pPtr = ptL.Count + 1;
            ptL.Add((byte)(0x80 | ((pwVal >> 8) & 0x0F)));
            ptR.Add((byte)(pwVal & 0xFF));
            ptL.Add(0xFF);
            ptR.Add(0x00);
            return pPtr;
        }

        int modSpeedPtr = 0;
        var stL = tables.StL;
        var stR = tables.StR;
        if (stL.Count < 254)
        {
            int shiftAdd = msScale > 1.0 ? PyMath.RoundToInt(Math.Log2(msScale)) : 0;
            int vibCmp = Math.Max(4, Math.Min(0x7E, PyMath.RoundToInt(0x0A * msScale) & 0xFE));
            int vibShift = Math.Min(7, 0x06 + shiftAdd);
            stL.Add((byte)(0x80 | vibCmp));
            stR.Add((byte)vibShift);
            modSpeedPtr = stL.Count;
        }

        int silentModWp = AppendWt([(RingmodSilentWave, (byte)0x00)]);
        int silentModId = instruments.Count + 1;
        instruments.Add(new InstrumentDef
        {
            Id = silentModId,
            Name = "RingMod Silent",
            Ad = RingmodSilentAd,
            Sr = RingmodSilentSr,
            WtPtr = silentModWp,
            PtPtr = 0,
            FtPtr = 0,
            StPtr = modSpeedPtr,
            VibDelay = 0x00,
            GateTimer = RingmodSilentGt,
            FirstWave = RingmodSilentFw,
            IsWtScaled = true,
            IsRingmodModulator = true,
        });
        instMaxWtRel[silentModId] = 0;
        int instSlotsUsed = usedInstsNow.Count + 1;

        var carrierWtCache = new Dictionary<(string ProfileKey, byte EffWave, bool NoiseAtt), int>();
        var carrierPwCache = new Dictionary<int, int>();
        var carrierInstCache = new Dictionary<(int SrcInst, string ProfileKey), int>();
        int activated = 0;

        foreach (var cand in candidates)
        {
            var ck = (cand.SrcInst, cand.ProfileKey);
            if (!carrierInstCache.TryGetValue(ck, out int carrierId))
            {
                if (instSlotsUsed + 1 > Gt2MaxInstruments)
                    continue;

                byte effWave = cand.CWave;
                int effPwPtr = 0;
                if (effWave == RingmodHybridWave && cand.Pw12 > 0)
                {
                    if (!carrierPwCache.TryGetValue(cand.Pw12, out effPwPtr))
                    {
                        effPwPtr = AllocPw(cand.Pw12);
                        carrierPwCache[cand.Pw12] = effPwPtr;
                    }
                    if (effPwPtr == 0)
                        effWave = RingmodCarrierWave;
                }

                var wtK = (cand.ProfileKey, effWave, cand.NoiseAtt);
                if (!carrierWtCache.TryGetValue(wtK, out int carrierWp))
                {
                    var cWtRows = BuildRingmodCarrierWtRows(cand.MalletPingSec, effFps, effWave, cand.NoiseAtt);
                    if (wtL.Count + cWtRows.Count + 1 > Gt2MaxWtblSafeRows)
                        continue;
                    carrierWp = AppendWt(cWtRows);
                    carrierWtCache[wtK] = carrierWp;
                }

                var srcDef = instruments[cand.SrcInst - 1];
                var cIns = srcDef.Clone();
                cIns.Id = instruments.Count + 1;
                string baseNm = string.IsNullOrEmpty(srcDef.Name) ? "Bell" : srcDef.Name;
                string rmNm = (baseNm.Length > 12 ? baseNm[..12] : baseNm) + " RM";
                cIns.Name = rmNm.Length > 15 ? rmNm[..15] : rmNm;
                cIns.WtPtr = carrierWp;
                cIns.PtPtr = effPwPtr;
                cIns.FtPtr = 0;
                cIns.StPtr = 0;
                cIns.VibDelay = 0;
                cIns.FirstWave = ((srcDef.GateTimer & 0x80) != 0 || srcDef.FirstWave == 0xFF)
                    ? srcDef.FirstWave
                    : (byte)0x09;
                cIns.IsWtScaled = true;
                cIns.IsRingmodCarrier = true;
                instruments.Add(cIns);
                carrierId = cIns.Id;
                instMaxWtRel[carrierId] = cand.MalletPingSec > 0.0 ? 12 : 0;
                carrierInstCache[ck] = carrierId;
                instSlotsUsed++;
            }

            int r = cand.R;
            int origCh = cand.OrigCh;
            int targetCh = cand.TargetCh;
            int targetModV = cand.TargetModV;
            int noteR1 = cand.NoteR1;

            if (targetCh != origCh)
            {
                if (chRows[origCh][r].Cmd == 0x06 && chRows[targetCh][r].Cmd == 0)
                {
                    chRows[targetCh][r].Cmd = chRows[origCh][r].Cmd;
                    chRows[targetCh][r].Data = chRows[origCh][r].Data;
                    chRows[origCh][r].Cmd = 0;
                    chRows[origCh][r].Data = 0;
                }
                chRows[origCh][r].Note = 0xBD;
                chRows[origCh][r].Inst = 0;
                for (int k = r; k < noteR1; k++)
                {
                    chActiveEv[targetCh][k] = chActiveEv[origCh][k];
                    chActiveEv[origCh][k] = null;
                    chInstAt[origCh][k] = 0;
                }
                if (noteR1 < totalRows && chRows[origCh][noteR1].Note == 0xBE && chRows[origCh][noteR1].Inst == 0)
                    chRows[origCh][noteR1].Note = 0xBD;
                if (noteR1 < totalRows && chActiveEv[targetCh][noteR1] is null && chRows[targetCh][noteR1].Note == 0xBD)
                    chRows[targetCh][noteR1].Note = 0xBE;
            }

            chRows[targetCh][r].Note = cand.CarrierGtNote;
            chRows[targetCh][r].Inst = (byte)carrierId;
            for (int k = r; k < noteR1; k++)
                chInstAt[targetCh][k] = carrierId;

            chRows[targetModV][r].Note = cand.ModGtNote;
            chRows[targetModV][r].Inst = (byte)silentModId;
            var modEv = new QuantizedEvent
            {
                R0 = r,
                R1 = noteR1,
                Pitch = (cand.ModGtNote - 0x60) + 12,
                Dyn = 0.0,
                Extra = new Dictionary<string, object?>
                {
                    ["is_ringmod_mod"] = true,
                    ["carrier_ch"] = targetCh,
                },
            };
            for (int k = r; k < noteR1; k++)
                chActiveEv[targetModV][k] = modEv;
            activated++;
        }

        return activated;
    }

    public static int ApplyDualVoiceLayering(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int[][] chInstAt,
        int totalRows,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, int> instMaxWtRel,
        ChannelAudibilityMap? audibilityMap = null,
        bool[][]? chTailRing = null)
    {
        int numCh = chRows.Length;
        if (numCh < 6 || totalRows <= 0)
            return 0;

        bool hasAnyLayered = instruments.Any(ins => ins.DualLayerInstId > 0);
        if (!hasAnyLayered)
            return 0;

        int layeredNotes = 0;
        for (int r = 0; r < totalRows; r++)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                var rowC = chRows[ch][r];
                if (rowC.Note < 0x60 || rowC.Note > 0xBC || rowC.Inst <= 0)
                    continue;
                int srcId = rowC.Inst;
                if (srcId > instruments.Count)
                    continue;
                var srcDef = instruments[srcId - 1];
                int layerBId = srcDef.DualLayerInstId;
                if (layerBId < 1 || layerBId > instruments.Count)
                    continue;
                var ev = chActiveEv[ch][r];
                if (ev is null ||
                    GetExtraBool(ev, "is_drum") ||
                    GetExtraBool(ev, "is_reverb_echo") ||
                    GetExtraBool(ev, "is_ringmod_mod") ||
                    GetExtraBool(ev, "is_layer_secondary"))
                    continue;

                int r1 = Math.Min(totalRows, Math.Max(r + 1, ev.R1));
                for (int kNx = r + 1; kNx < r1; kNx++)
                {
                    if (chRows[ch][kNx].Note >= 0x60 && chRows[ch][kNx].Note <= 0xBC)
                    {
                        r1 = kNx;
                        break;
                    }
                }
                if (r1 <= r)
                    continue;

                int ownChip = DualSid.SidChipOf(ch);
                var (cc0, cc1, cc2) = DualSid.ChipChannels(ownChip);
                int[] candChs = new[] { cc0, cc1, cc2 }.Where(c => c != ch && c < numCh).ToArray();

                double cDyn = ev.Dyn;
                double cDb = 20.0 * Math.Log10(Math.Max(1e-4, cDyn));
                int cPitch = ev.Pitch > 0 ? ev.Pitch : ((rowC.Note - 0x60) + 12);

                int? chosenB = null;
                foreach (int cb in candChs)
                {
                    bool freeOk = true;
                    for (int k = r; k < r1; k++)
                    {
                        if (chActiveEv[cb][k] is not null)
                        {
                            freeOk = false;
                            break;
                        }
                        var rkB = chRows[cb][k];
                        if ((rkB.Note >= 0x60 && rkB.Note <= 0xBC) || rkB.Note == 0xBF || rkB.Inst != 0)
                        {
                            freeOk = false;
                            break;
                        }
                        if (k == r && rkB.Cmd != 0)
                        {
                            freeOk = false;
                            break;
                        }
                        if (chTailRing is not null && chTailRing[cb][k])
                        {
                            if (audibilityMap is null || !audibilityMap.IsMasked(cb, k, cDb, cPitch))
                            {
                                freeOk = false;
                                break;
                            }
                        }
                        else if (k == r && audibilityMap is not null)
                        {
                            if (!audibilityMap.IsMasked(cb, k, cDb, cPitch))
                            {
                                freeOk = false;
                                break;
                            }
                        }
                    }
                    if (freeOk)
                    {
                        chosenB = cb;
                        break;
                    }
                }

                if (chosenB is not { } cbChosen)
                    continue;

                var bDef = instruments[layerBId - 1];
                int bNote = MidiParser.MidiPitchToGt(cPitch, instMaxWtRel.GetValueOrDefault(layerBId, 0));
                chRows[cbChosen][r].Note = (byte)bNote;
                chRows[cbChosen][r].Inst = (byte)layerBId;

                int bBaseS = bDef.BaseS;
                int bBaseR = bDef.BaseR;
                if (bBaseS >= 2 && cDyn < 0.92)
                {
                    int scS = Math.Max(1, Math.Min(bBaseS, (int)(bBaseS * cDyn + 0.5)));
                    if (scS < bBaseS && chRows[cbChosen][r].Cmd == 0)
                    {
                        chRows[cbChosen][r].Cmd = 0x06;
                        chRows[cbChosen][r].Data = (byte)((scS << 4) | bBaseR);
                    }
                }
                if (r1 < totalRows && chActiveEv[cbChosen][r1] is null && chRows[cbChosen][r1].Note == 0xBD)
                    chRows[cbChosen][r1].Note = 0xBE;

                var layerEv = new QuantizedEvent
                {
                    R0 = r,
                    R1 = r1,
                    Pitch = cPitch,
                    Dyn = cDyn,
                    Prog = ev.Prog,
                    Progs = [.. ev.Progs],
                    Extra = new Dictionary<string, object?> { ["is_layer_secondary"] = true },
                };
                for (int k = r; k < r1; k++)
                {
                    chActiveEv[cbChosen][k] = layerEv;
                    chInstAt[cbChosen][k] = layerBId;
                }
                layeredNotes++;
            }
        }

        if (layeredNotes > 0)
            Console.WriteLine($"  [Dual-Voice Layering] {layeredNotes} Noten dynamisch auf freien SID-Stimmen gelayert.");
        return layeredNotes;
    }

    public static int InjectHardwareReverbEcho(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int totalRows,
        List<InstrumentDef> instruments,
        Dictionary<int, int> instMaxWtRel,
        double secPerRow = 0.08,
        bool? reverb = null,
        int? maxRamBytes = null,
        int barRows = 16,
        bool[][]? chTailRing = null,
        SongTables? tables = null,
        int multispeed = 1)
    {
        if (reverb is false || totalRows < 8)
            return 0;

        int numChR = chRows.Length;
        var usedInsts = new HashSet<int>();
        for (int c = 0; c < numChR; c++)
        {
            for (int r = 0; r < totalRows; r++)
            {
                if (chRows[c][r].Inst > 0)
                    usedInsts.Add(chRows[c][r].Inst);
            }
        }
        int usedInstCnt = usedInsts.Count;
        int maxUsedCap = reverb is null ? 61 : 63;
        if (usedInstCnt >= maxUsedCap)
            return 0;

        barRows = Math.Max(4, barRows > 0 ? barRows : 16);
        int beatRows = Math.Max(2, barRows / 4);
        int delay = Math.Max(1, Math.Min(3, PyMath.RoundToInt(0.14 / Math.Max(0.03, secPerRow > 0.0 ? secPerRow : 0.10))));
        int minEchoGap = Math.Max(8, barRows / 2);

        var echoCloneCache = new Dictionary<(int SrcId, bool UseHrCh2), int>();
        var fallbackClone = new Dictionary<bool, int>();

        int GetOrCreateEchoInst(int srcId, int chTarget)
        {
            bool useHrCh2 = PyMath.Mod(chTarget, 3) == 2;
            var ck = (srcId, useHrCh2);
            if (echoCloneCache.TryGetValue(ck, out int cached))
                return cached;
            if (echoCloneCache.Count >= 2)
            {
                if (fallbackClone.TryGetValue(useHrCh2, out int fb))
                    return fb;
                return echoCloneCache.Values.First();
            }
            if (usedInstCnt + echoCloneCache.Count >= 63)
                return echoCloneCache.Count > 0 ? echoCloneCache.Values.First() : 0;

            var srcDef = instruments[srcId - 1];
            const byte echoR = 0x07;
            int echoWp = srcDef.WtPtr;
            const byte wSust = 0x11;
            double msE = multispeed == 0 ? 0.5 : multispeed;
            double effFpsE = 50.125 * msE;
            if (tables is not null)
            {
                int gateTicks = Math.Max(1, Math.Min(0x0F, PyMath.RoundToInt(0.018 * effFpsE)));
                byte wRel = wSust & 0xFE;
                echoWp = tables.WtL.Count + 1;
                tables.WtL.Add(wSust); tables.WtR.Add(0x00);
                tables.WtL.Add((byte)gateTicks); tables.WtR.Add(0x00);
                tables.WtL.Add(wRel); tables.WtR.Add(0x00);
                tables.WtL.Add(0xFF); tables.WtR.Add(0x00);
            }

            byte echoGt = (byte)Math.Max(2, Math.Min(0x0F, PyMath.RoundToInt(2.0 * msE)));
            var echoIns = srcDef.Clone();
            int echoId = instruments.Count + 1;
            echoIns.Id = echoId;
            string baseNm = string.IsNullOrEmpty(srcDef.Name) ? "Echo" : srcDef.Name;
            string halNm = (baseNm.Length > 11 ? baseNm[..11] : baseNm) + " Hal";
            echoIns.Name = halNm.Length > 15 ? halNm[..15] : halNm;
            echoIns.Ad = 0x80;
            echoIns.Sr = echoR;
            echoIns.WtPtr = echoWp;
            echoIns.PtPtr = 0;
            echoIns.FtPtr = 0;
            echoIns.StPtr = 0;
            echoIns.VibDelay = 0;
            echoIns.GateTimer = echoGt;
            echoIns.FirstWave = 0xFF;
            echoIns.IsMelodicClone = true;
            echoIns.IsWtScaled = true;

            instruments.Add(echoIns);
            instMaxWtRel[echoId] = instMaxWtRel.GetValueOrDefault(srcId, 0);
            echoCloneCache[ck] = echoId;
            fallbackClone.TryAdd(useHrCh2, echoId);
            return echoId;
        }

        int lastEchoR = -999;
        int injected = 0;

        for (int r = 0; r < totalRows; r++)
        {
            if (r - lastEchoR < minEchoGap)
                continue;

            int? leadCh = null;
            if (numChR == 3)
            {
                if (chRows[0][r].Note >= 0x60 && chRows[0][r].Note <= 0xBC)
                    leadCh = 0;
            }
            else
            {
                for (int cL = 0; cL < numChR; cL++)
                {
                    if (chRows[cL][r].Note >= 0x60 && chRows[cL][r].Note <= 0xBC &&
                        chActiveEv[cL][r]?.PrefCh == 0)
                    {
                        leadCh = cL;
                        break;
                    }
                }
            }
            if (leadCh is not { } lCh)
                continue;

            int srcId = chRows[lCh][r].Inst;
            if (srcId < 1 || srcId > instruments.Count)
                continue;
            if (GmPrograms.PercussionTransientInsts.Contains(srcId) ||
                instruments[srcId - 1].IsChord ||
                instruments[srcId - 1].IsAutotunedPerc)
                continue;

            var ev0 = chActiveEv[lCh][r];
            if (ev0 is null ||
                GetExtraBool(ev0, "is_drum") ||
                GetExtraBool(ev0, "is_layer_secondary") ||
                GmPrograms.AllPercProgs.Contains(ev0.Prog) ||
                ev0.Dyn < 0.45)
                continue;

            int evDur = ev0.R1 - ev0.R0;
            int endR = Math.Min(totalRows, ev0.R1);
            bool hasRestTail = true;
            int tailEnd = Math.Min(totalRows, endR + 2);
            for (int k = endR; k < tailEnd; k++)
            {
                if (chActiveEv[lCh][k] is not null)
                {
                    hasRestTail = false;
                    break;
                }
            }
            hasRestTail = hasRestTail && (endR + 2 <= totalRows || endR == totalRows);
            if (!(evDur >= Math.Max(4, beatRows) || hasRestTail))
                continue;

            int echoR0 = r + delay;
            if (echoR0 + 3 > totalRows)
                break;

            var (oc0, oc1, oc2) = DualSid.ChipChannels(DualSid.SidChipOf(lCh));
            int[] candChs = (numChR == 3 && maxRamBytes is not null)
                ? [1]
                : new[] { oc0, oc1, oc2 }.Where(ce => ce != lCh && ce < numChR).ToArray();

            foreach (int ec in candChs)
            {
                int avail = 0;
                int limitK = Math.Min(totalRows, echoR0 + 6);
                for (int k = echoR0; k < limitK; k++)
                {
                    bool tailBusy = chTailRing is not null && (chTailRing[ec][k] || chTailRing[lCh][k]);
                    bool clashHere = false;
                    for (int ocH = 0; ocH < numChR; ocH++)
                    {
                        if (ocH == ec)
                            continue;
                        var evH = chActiveEv[ocH][k];
                        if (evH is not null && !GetExtraBool(evH, "is_drum"))
                        {
                            int ivH = Math.Abs(evH.Pitch - ev0.Pitch) % 12;
                            if (ivH is 1 or 6 or 11)
                            {
                                clashHere = true;
                                break;
                            }
                        }
                    }
                    if (chActiveEv[ec][k] is null &&
                        !tailBusy &&
                        !clashHere &&
                        chRows[ec][k].Note == 0xBD &&
                        chRows[ec][k].Inst == 0 &&
                        chRows[ec][k].Cmd == 0)
                    {
                        avail++;
                    }
                    else
                    {
                        break;
                    }
                }

                int maxEchoLen = (echoR0 + avail == totalRows) ? avail : (avail - 1);
                if (maxEchoLen >= 3)
                {
                    int echoInstId = GetOrCreateEchoInst(srcId, ec);
                    if (echoInstId <= 0)
                        break;
                    int echoLen = Math.Min(4, maxEchoLen);
                    int gtEcho = MidiParser.MidiPitchToGt(ev0.Pitch, instMaxWtRel.GetValueOrDefault(echoInstId, 0));
                    chRows[ec][echoR0].Note = (byte)gtEcho;
                    chRows[ec][echoR0].Inst = (byte)echoInstId;
                    chRows[ec][echoR0 + echoLen - 1].Note = 0xBE;
                    var echoEv = new QuantizedEvent
                    {
                        R0 = echoR0,
                        R1 = echoR0 + echoLen - 1,
                        Pitch = ev0.Pitch,
                        Dyn = ev0.Dyn * 0.45,
                        Progs = [.. ev0.Progs],
                        Extra = new Dictionary<string, object?> { ["is_reverb_echo"] = true },
                    };
                    for (int ke = echoR0; ke < echoR0 + echoLen - 1; ke++)
                        chActiveEv[ec][ke] = echoEv;
                    lastEchoR = r;
                    injected++;
                    break;
                }
            }
        }

        return injected;
    }

    private sealed record FtProgInfo(int Mode, int ResMask, int Cutoff, int SteadyCutoff, int ContPtr);

    public static void ApplyStage3FilterSovereignty(
        TrackerRow[][] chRows,
        QuantizedEvent?[][] chActiveEv,
        int totalRows,
        List<InstrumentDef> instruments,
        SongTables tables,
        IReadOnlyDictionary<int, int> origInstFp,
        IReadOnlyDictionary<int, int>? secFtMap,
        Func<int, int> getSecIdFn,
        string sidModel = "8580",
        int multispeed = 1,
        int barRows = 16,
        (int C0, int C1, int C2)? chipChTuple = null,
        IReadOnlyDictionary<int, HashSet<int>>? globalFiltInstsBySec = null)
    {
        var (c0, c1, c2) = chipChTuple ?? (0, 1, 2);
        int[] chipChArr = [c0, c1, c2];
        int[] chipRevTuple = [c2, c1, c0];
        var ftLRef = tables.FtL;
        var ftRRef = tables.FtR;
        int? ftBypassFp = null;
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);

        int GetOrCreateBypassFp()
        {
            if (ftBypassFp is { } cached)
                return cached;
            for (int idxB = 0; idxB < ftLRef.Count - 1; idxB++)
            {
                if (ftLRef[idxB] == 0x90 && ftRRef[idxB] == 0x00 &&
                    ftLRef[idxB + 1] == 0xFF && ftRRef[idxB + 1] == 0x00)
                {
                    ftBypassFp = idxB + 1;
                    return ftBypassFp.Value;
                }
            }
            if (ftLRef.Count <= 253)
            {
                ftBypassFp = ftLRef.Count + 1;
                ftLRef.Add(0x90); ftLRef.Add(0xFF);
                ftRRef.Add(0x00); ftRRef.Add(0x00);
                return ftBypassFp.Value;
            }
            return 0;
        }

        FtProgInfo? ParseFtProg(int fpPtr)
        {
            if (fpPtr < 1 || fpPtr > ftLRef.Count)
                return null;
            int idx = fpPtr - 1;
            if (ftLRef[idx] < 0x80 || ftLRef[idx] == 0xFF)
                return null;
            int mode = ftLRef[idx] & 0xF0;
            int resMask = ftRRef[idx] & 0xFF;
            int cutoff = (idx + 1 < ftLRef.Count && ftLRef[idx + 1] == 0x00) ? (ftRRef[idx + 1] & 0xFF) : 0x7C;
            int cur = idx + 1;
            var visitedF = new HashSet<int>();
            int stepsSim = 0;
            int simCutoff = cutoff;
            var cutoffsSeen = new List<int>();
            while (cur >= 0 && cur < ftLRef.Count && !visitedF.Contains(cur) && stepsSim < 32)
            {
                visitedF.Add(cur);
                byte fl = ftLRef[cur];
                byte fr = ftRRef[cur];
                if (fl == 0xFF)
                {
                    if (fr == 0 || fr > ftLRef.Count)
                        break;
                    cur = fr - 1;
                    if (visitedF.Contains(cur))
                        break;
                    continue;
                }
                if (fl >= 0x80)
                {
                }
                else if (fl == 0x00)
                {
                    simCutoff = fr & 0xFF;
                    cutoffsSeen.Add(simCutoff);
                }
                else
                {
                    int deltaS = fr >= 128 ? fr - 256 : fr;
                    simCutoff = Math.Max(0, Math.Min(255, simCutoff + fl * deltaS));
                    cutoffsSeen.Add(simCutoff);
                }
                cur++;
                stepsSim++;
            }
            int steadyCutoff = cutoffsSeen.Count > 0 ? cutoffsSeen[^1] : cutoff;
            int contPtr = fpPtr + 2;
            if (contPtr > ftLRef.Count)
                contPtr = 0;
            return new FtProgInfo(mode, resMask, cutoff, steadyCutoff, contPtr);
        }

        var ftFadeCache = new Dictionary<(int SrcFp, int DstFp, int? OverrideC0), int>();

        int GetOrBuildFadeFp(int srcFp, int dstFp, int? overrideC0 = null)
        {
            if (dstFp == 0)
                return srcFp > 0 ? GetOrCreateBypassFp() : 0;
            if (srcFp == dstFp && overrideC0 is null)
                return dstFp;
            if (srcFp <= 0)
                return dstFp;

            var cacheK = (srcFp, dstFp, overrideC0);
            if (ftFadeCache.TryGetValue(cacheK, out int cached))
                return cached;

            var srcInfo = ParseFtProg(srcFp);
            var dstInfo = ParseFtProg(dstFp);
            if (srcInfo is null || dstInfo is null || ftLRef.Count > 246)
                return dstFp;

            int c0Val = overrideC0 ?? srcInfo.SteadyCutoff;
            int c1Val = dstInfo.Cutoff;
            int diff = c1Val - c0Val;
            if (diff == 0)
                return dstFp;

            bool needHdr = srcInfo.Mode != dstInfo.Mode || srcInfo.ResMask != dstInfo.ResMask;
            if (Math.Abs(diff) <= 3 && !needHdr)
                return dstFp;

            int fadeStart = ftLRef.Count + 1;
            ftLRef.Add((byte)dstInfo.Mode);
            ftRRef.Add((byte)dstInfo.ResMask);
            ftLRef.Add(0x00);
            ftRRef.Add((byte)(c0Val & 0xFF));

            int absDiff = Math.Abs(diff);
            if (absDiff > 0)
            {
                int stepMag1x = absDiff <= 28 ? 1 : (absDiff <= 64 ? 2 : 3);
                int minFade1x = absDiff >= 6 ? 16 : 8;
                int ticks1x = Math.Max(minFade1x, Math.Min(64, absDiff / stepMag1x));
                if (msScale == 1.0)
                {
                    int delta = diff > 0 ? stepMag1x : (256 - stepMag1x);
                    ftLRef.Add((byte)(ticks1x & 0xFF));
                    ftRRef.Add((byte)(delta & 0xFF));
                }
                else
                {
                    int targetTicks = Math.Max(1, Math.Min(127, PyMath.RoundToInt(ticks1x * msScale)));
                    if (msScale < 1.0 || absDiff >= targetTicks)
                    {
                        int stepMag = Math.Max(1, Math.Min(127, PyMath.RoundToInt(absDiff / (double)targetTicks)));
                        int ticks = Math.Max(1, Math.Min(127, absDiff / stepMag));
                        int delta = diff > 0 ? stepMag : (256 - stepMag);
                        ftLRef.Add((byte)(ticks & 0xFF));
                        ftRRef.Add((byte)(delta & 0xFF));
                    }
                    else if (ftLRef.Count < 200 && targetTicks - absDiff >= 4)
                    {
                        int nChunks = Math.Min(absDiff, Math.Min(6, Math.Max(2, (215 - ftLRef.Count) / 2)));
                        int baseS = absDiff / nChunks;
                        int remS = absDiff % nChunks;
                        int totalHold = Math.Min(127 * nChunks, Math.Max(nChunks, targetTicks - absDiff));
                        int baseH = totalHold / nChunks;
                        int remH = totalHold % nChunks;
                        byte delta1 = (byte)(diff > 0 ? 1 : 255);
                        for (int ci = 0; ci < nChunks; ci++)
                        {
                            int cs = baseS + (ci < remS ? 1 : 0);
                            int ch = baseH + (ci < remH ? 1 : 0);
                            if (cs > 0)
                            {
                                ftLRef.Add((byte)(cs & 0xFF));
                                ftRRef.Add(delta1);
                            }
                            if (ch > 0 && ci < nChunks - 1)
                            {
                                ftLRef.Add((byte)(Math.Min(127, ch) & 0xFF));
                                ftRRef.Add(0x00);
                            }
                        }
                    }
                    else
                    {
                        byte delta1 = (byte)(diff > 0 ? 1 : 255);
                        ftLRef.Add((byte)(Math.Min(127, absDiff) & 0xFF));
                        ftRRef.Add(delta1);
                    }
                }
            }

            int jmpDst = (dstFp < ftLRef.Count && ftLRef[dstFp] == 0x00) ? (dstFp + 1) : dstFp;
            ftLRef.Add(0xFF);
            ftRRef.Add((byte)(jmpDst & 0xFF));
            ftFadeCache[cacheK] = fadeStart;
            return fadeStart;
        }

        Dictionary<int, int>? effSecFtMap = secFtMap is not null ? new Dictionary<int, int>(secFtMap) : null;
        if (effSecFtMap is not null && totalRows > 0)
        {
            var layerBToParent = new Dictionary<int, int>();
            for (int pIdx = 1; pIdx <= instruments.Count; pIdx++)
            {
                int lbId = instruments[pIdx - 1].DualLayerInstId;
                if (lbId > 0)
                    layerBToParent[lbId] = pIdx;
            }
            var secRowsMap = new Dictionary<int, List<int>>();
            for (int r = 0; r < totalRows; r++)
            {
                int sId = getSecIdFn(r);
                if (!secRowsMap.TryGetValue(sId, out var rList))
                {
                    rList = [];
                    secRowsMap[sId] = rList;
                }
                rList.Add(r);
            }
            var maskCloneCache = new Dictionary<(int FpS, int NewResMask), int>();
            var secScan = new Dictionary<int, (int FpS, int ModeS, int CurResMask, int CurMask, HashSet<int> FiltInsts, HashSet<int>[] UnfiltInstsByLc, bool[] PercByLc)>();
            var chipFiltInstsByMode = new Dictionary<int, HashSet<int>>();

            foreach (var (sId, sRows) in secRowsMap)
            {
                int fpS = effSecFtMap.GetValueOrDefault(sId, 0);
                if (fpS < 1 || fpS > ftLRef.Count || ftLRef[fpS - 1] < 0x80 || ftLRef[fpS - 1] == 0xFF)
                    continue;
                int modeS = ftLRef[fpS - 1] & 0xF0;
                int curResMask = ftRRef[fpS - 1] & 0xFF;
                int curMask = curResMask & 0x07;
                if (curMask == 0)
                    continue;

                var filtInsts = globalFiltInstsBySec is not null && globalFiltInstsBySec.TryGetValue(sId, out var gSet)
                    ? new HashSet<int>(gSet)
                    : new HashSet<int>();
                var unfiltInstsByLc = new HashSet<int>[] { [], [], [] };
                var percByLc = new bool[3];

                foreach (int r in sRows)
                {
                    for (int lc = 0; lc < 3; lc++)
                    {
                        int chIdx = chipChArr[lc];
                        byte nb = chRows[chIdx][r].Note;
                        int insId = chRows[chIdx][r].Inst;
                        if (nb < 0x60 || nb > 0xBC || insId <= 0 || insId > instruments.Count)
                            continue;
                        var insD = instruments[insId - 1];
                        if (GmPrograms.PercussionTransientInsts.Contains(insId) || insD.IsAutotunedPerc)
                        {
                            percByLc[lc] = true;
                            continue;
                        }
                        if (insD.IsRingmodModulator)
                            continue;
                        int canonId = layerBToParent.GetValueOrDefault(insId, insId);
                        if ((curMask & (1 << lc)) != 0)
                            filtInsts.Add(canonId);
                        else
                            unfiltInstsByLc[lc].Add(canonId);
                    }
                }

                if (!chipFiltInstsByMode.TryGetValue(modeS, out var modeSet))
                {
                    modeSet = [];
                    chipFiltInstsByMode[modeS] = modeSet;
                }
                modeSet.UnionWith(filtInsts);
                if (curMask != 0x07)
                    secScan[sId] = (fpS, modeS, curResMask, curMask, filtInsts, unfiltInstsByLc, percByLc);
            }

            foreach (var (sId, item) in secScan)
            {
                var effFiltInsts = new HashSet<int>(item.FiltInsts);
                if (chipFiltInstsByMode.TryGetValue(item.ModeS, out var mSet))
                    effFiltInsts.UnionWith(mSet);
                int addBits = 0;
                for (int lc = 0; lc < 3; lc++)
                {
                    if ((item.CurMask & (1 << lc)) == 0 &&
                        !item.PercByLc[lc] &&
                        item.UnfiltInstsByLc[lc].Overlaps(effFiltInsts))
                    {
                        addBits |= (1 << lc);
                    }
                }
                if (addBits != 0)
                {
                    int newResMask = (item.CurResMask & 0xF8) | (item.CurMask | addBits);
                    var ck = (item.FpS, newResMask);
                    if (maskCloneCache.TryGetValue(ck, out int cachedFp))
                    {
                        effSecFtMap[sId] = cachedFp;
                    }
                    else if (ftLRef.Count + 4 <= 253)
                    {
                        int newFp = ftLRef.Count + 1;
                        ftLRef.Add(ftLRef[item.FpS - 1]);
                        ftRRef.Add((byte)newResMask);
                        int nxtI = item.FpS;
                        int copied = 0;
                        while (nxtI < ftLRef.Count && copied < 6 && ftLRef.Count < 254)
                        {
                            byte flC = ftLRef[nxtI];
                            byte frC = ftRRef[nxtI];
                            ftLRef.Add(flC);
                            ftRRef.Add(frC);
                            copied++;
                            nxtI++;
                            if (flC == 0xFF)
                                break;
                        }
                        maskCloneCache[ck] = newFp;
                        effSecFtMap[sId] = newFp;
                    }
                }
            }
        }

        var rowDesiredFp = new int[totalRows];
        int lastSeenFp = 0;
        int? firstCh0MelR = null;
        for (int r = 0; r < totalRows; r++)
        {
            if (effSecFtMap is not null)
            {
                rowDesiredFp[r] = effSecFtMap.GetValueOrDefault(getSecIdFn(r), 0);
                continue;
            }
            int ins0 = chRows[c0][r].Inst;
            if (ins0 > 0 &&
                !GmPrograms.PercussionTransientInsts.Contains(ins0) &&
                !instruments[ins0 - 1].IsChord &&
                !instruments[ins0 - 1].IsAutotunedPerc)
            {
                firstCh0MelR ??= r;
                lastSeenFp = origInstFp.GetValueOrDefault(ins0, 0);
            }
            else if (chActiveEv[c0][r] is null && ins0 == 0)
            {
                foreach (int cF in new[] { c1, c2 })
                {
                    int insF = chRows[cF][r].Inst;
                    if (insF > 0 && origInstFp.GetValueOrDefault(insF, 0) > 0)
                    {
                        lastSeenFp = origInstFp[insF];
                        break;
                    }
                }
            }
            rowDesiredFp[r] = lastSeenFp;
        }

        if (secFtMap is null && totalRows > 0)
        {
            if (firstCh0MelR is { } fR)
            {
                if (fR > 0 && rowDesiredFp[0] == 0 && rowDesiredFp[fR] > 0)
                {
                    int leadFp = rowDesiredFp[fR];
                    for (int r = 0; r < fR; r++)
                    {
                        if (rowDesiredFp[r] == 0)
                            rowDesiredFp[r] = leadFp;
                        else
                            break;
                    }
                }
            }
            else
            {
                int firstNzFp = rowDesiredFp.FirstOrDefault(fp => fp > 0);
                if (firstNzFp > 0)
                {
                    for (int r = 0; r < totalRows; r++)
                    {
                        if (rowDesiredFp[r] == 0)
                            rowDesiredFp[r] = firstNzFp;
                        else
                            break;
                    }
                }
            }
        }

        bool StartsPerNoteFilter(int chIdx, int rowIdx)
        {
            var row = chRows[chIdx][rowIdx];
            int insId = row.Inst;
            return row.Note >= 0x60 && row.Note <= 0xBC &&
                   insId >= 1 && insId <= instruments.Count &&
                   instruments[insId - 1].IsPerNoteFilter;
        }

        int initFp = totalRows > 0 ? rowDesiredFp[0] : 0;
        int activeFp = initFp;
        int lastFpChangeR = initFp > 0 ? 0 : -24;
        bool hasAnyFp = rowDesiredFp.Any(fp => fp > 0);
        int r0Fp = initFp > 0 ? initFp : ((totalRows > 0 && hasAnyFp) ? GetOrCreateBypassFp() : 0);

        if (r0Fp > 0)
        {
            bool placedInit = false;
            foreach (int cFp in chipRevTuple)
            {
                if (chRows[cFp][0].Cmd == 0 && !StartsPerNoteFilter(cFp, 0))
                {
                    chRows[cFp][0].Cmd = 0x0A;
                    chRows[cFp][0].Data = (byte)r0Fp;
                    placedInit = true;
                    break;
                }
            }
            if (!placedInit)
            {
                int[] fbChs = new[] { c1, c2, c0 }.Where(cFb => !StartsPerNoteFilter(cFb, 0)).ToArray();
                if (fbChs.Length > 0)
                {
                    int cFb = fbChs[0];
                    byte prevCmd = chRows[cFb][0].Cmd;
                    byte prevArg = chRows[cFb][0].Data;
                    int insR0 = chRows[cFb][0].Inst;
                    if (prevCmd == 0x06 && insR0 > 0)
                    {
                        var usedSet = new HashSet<int>();
                        foreach (var chX in chRows)
                            foreach (var rx in chX)
                                if (rx.Inst > 0) usedSet.Add(rx.Inst);
                        if (usedSet.Count < 63)
                        {
                            var cloneIns = instruments[insR0 - 1].Clone();
                            cloneIns.Id = instruments.Count + 1;
                            cloneIns.Sr = prevArg;
                            instruments.Add(cloneIns);
                            chRows[cFb][0].Inst = (byte)cloneIns.Id;
                        }
                        else if (totalRows > 1 && chRows[cFb][1].Cmd == 0)
                        {
                            chRows[cFb][1].Cmd = 0x06;
                            chRows[cFb][1].Data = prevArg;
                        }
                    }
                    chRows[cFb][0].Cmd = 0x0A;
                    chRows[cFb][0].Data = (byte)r0Fp;
                }
            }
        }

        var secFpByRow = new int[totalRows];
        Array.Fill(secFpByRow, initFp);
        var secTransRows = new HashSet<int>();
        if (r0Fp > 0)
            secTransRows.Add(0);

        if (hasAnyFp)
        {
            int endLoop = Math.Max(8, totalRows - 16);
            for (int r = 8; r < endLoop; r++)
            {
                int candFp = rowDesiredFp[r];
                int minGap = activeFp == 0 ? 8 : 24;
                if (candFp != activeFp && r - lastFpChangeR >= minGap)
                {
                    bool onsetOk;
                    if (secFtMap is not null)
                    {
                        onsetOk = true;
                    }
                    else if (candFp == 0)
                    {
                        int ins0R = chRows[c0][r].Inst;
                        onsetOk = ins0R > 0 &&
                                  !GmPrograms.PercussionTransientInsts.Contains(ins0R) &&
                                  !instruments[ins0R - 1].IsChord &&
                                  !instruments[ins0R - 1].IsAutotunedPerc &&
                                  origInstFp.GetValueOrDefault(ins0R, 0) == 0;
                    }
                    else
                    {
                        onsetOk = chipChArr.Any(cChk =>
                            chRows[cChk][r].Inst > 0 &&
                            origInstFp.GetValueOrDefault(chRows[cChk][r].Inst, 0) == candFp);
                    }

                    bool stable16 = true;
                    int checkEnd = Math.Min(totalRows, r + 16);
                    for (int k = r; k < checkEnd; k++)
                    {
                        if (rowDesiredFp[k] != candFp)
                        {
                            stable16 = false;
                            break;
                        }
                    }

                    if (onsetOk && stable16)
                    {
                        int fadeFp = GetOrBuildFadeFp(activeFp, candFp);
                        if (fadeFp > 0)
                        {
                            bool placedFpSec = false;
                            (int RTry, bool AllowStealSr)[] searchPlan =
                            [
                                (r, false),
                                (r, true),
                                (Math.Min(totalRows - 1, r + 1), false),
                            ];
                            foreach (var (rTry, allowStealSr) in searchPlan)
                            {
                                var chOrder = chipRevTuple.OrderBy(ck => (chRows[ck][rTry].Note >= 0x60 && chRows[ck][rTry].Note <= 0xBC) ? 1 : 0);
                                foreach (int cFp in chOrder)
                                {
                                    byte fxCur = chRows[cFp][rTry].Cmd;
                                    bool canUse = fxCur == 0 || (allowStealSr && fxCur == 0x06);
                                    if (canUse && !StartsPerNoteFilter(cFp, rTry))
                                    {
                                        chRows[cFp][rTry].Cmd = 0x0A;
                                        chRows[cFp][rTry].Data = (byte)fadeFp;
                                        activeFp = candFp;
                                        lastFpChangeR = r;
                                        for (int rk = rTry; rk < totalRows; rk++)
                                            secFpByRow[rk] = candFp;
                                        secTransRows.Add(rTry);
                                        placedFpSec = true;
                                        break;
                                    }
                                }
                                if (placedFpSec)
                                    break;
                            }
                        }
                    }
                }
            }
        }

        var breathRows = new List<int>();
        if (hasAnyFp && totalRows >= 16 && ftLRef.Count < 245)
        {
            bool is6581F = string.Equals(sidModel, "6581", StringComparison.Ordinal);
            int stepSzF = is6581F ? 10 : 6;
            int minCF = is6581F ? 0x36 : 0x0A;
            int maxCF = is6581F ? 0xEC : 0xE4;

            var rowMelDyn = new double?[totalRows];
            var secDynVals = new Dictionary<int, List<double>>();
            for (int r = 0; r < totalRows; r++)
            {
                double sumD = 0.0;
                int cntD = 0;
                foreach (int c in chipChArr)
                {
                    var ev = chActiveEv[c][r];
                    if (ev is not null &&
                        !GetExtraBool(ev, "is_reverb_echo") &&
                        !GetExtraBool(ev, "is_ringmod_mod") &&
                        !GetExtraBool(ev, "is_drum"))
                    {
                        sumD += ev.Dyn;
                        cntD++;
                    }
                }
                if (cntD > 0)
                {
                    double dR = sumD / cntD;
                    rowMelDyn[r] = dR;
                    int sId = getSecIdFn(r);
                    if (!secDynVals.TryGetValue(sId, out var list))
                    {
                        list = [];
                        secDynVals[sId] = list;
                    }
                    list.Add(dR);
                }
            }

            var secMedDyn = new Dictionary<int, double>();
            foreach (var (sk, sv) in secDynVals)
            {
                sv.Sort();
                secMedDyn[sk] = sv[sv.Count / 2];
            }

            var ftBreathCache = new Dictionary<(int FromC, string SweepKey, int LoopDst), int>();

            int GetBreathFp(int baseFp, int fromC, int targetC)
            {
                var infoB = ParseFtProg(baseFp);
                if (infoB is null || infoB.Mode is not (0x90 or 0xB0))
                    return 0;
                int loopDst;
                if (baseFp < ftLRef.Count && ftLRef[baseFp] == 0x00)
                    loopDst = (baseFp + 1 < ftLRef.Count && ftLRef[baseFp + 1] != 0xFF) ? (baseFp + 2) : 0;
                else
                    loopDst = baseFp;

                int diffC = targetC - fromC;
                if (diffC == 0)
                    return 0;

                var sweepRows = new List<(byte L, byte R)>();
                int absDiff = Math.Abs(diffC);
                int reachedC;

                if (msScale == 1.0)
                {
                    int ticksR = absDiff >= 9 ? 3 : 2;
                    int stepMag = Math.Max(1, absDiff / ticksR);
                    byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                    sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                    reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                }
                else if (msScale < 1.0)
                {
                    int ticks1x = absDiff >= 9 ? 3 : 2;
                    int ticksR = Math.Max(1, PyMath.RoundToInt(ticks1x * msScale));
                    int stepMag = Math.Max(1, Math.Min(127, absDiff / ticksR));
                    byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                    sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                    reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                }
                else
                {
                    int targetTicks = Math.Max(1, Math.Min(127, PyMath.RoundToInt(0.080 * GmPrograms.PalFps * msScale)));
                    double durStep1Ms = absDiff * (1000.0 / (GmPrograms.PalFps * msScale));
                    if (absDiff >= targetTicks)
                    {
                        int stepMag = Math.Max(1, Math.Min(127, PyMath.RoundToInt(absDiff / (double)targetTicks)));
                        int ticksR = Math.Max(1, Math.Min(127, absDiff / stepMag));
                        byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                        sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                        reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                    }
                    else if (durStep1Ms >= 40.0 || ftLRef.Count >= 200)
                    {
                        int ticksR = Math.Min(127, absDiff);
                        byte deltaB = (byte)(diffC > 0 ? 1 : 255);
                        sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                        reachedC = fromC + (diffC > 0 ? ticksR : -ticksR);
                    }
                    else
                    {
                        int goalTicks = Math.Max(absDiff, Math.Min(127, PyMath.RoundToInt(0.060 * GmPrograms.PalFps * msScale)));
                        int nSegs = Math.Min(absDiff, 3);
                        int baseS = absDiff / nSegs;
                        int remS = absDiff % nSegs;
                        int totalHold = Math.Max(0, goalTicks - absDiff);
                        int nHolds = Math.Max(1, nSegs - 1);
                        int baseH = totalHold / nHolds;
                        int remH = totalHold % nHolds;
                        byte delta1 = (byte)(diffC > 0 ? 1 : 255);
                        for (int si = 0; si < nSegs; si++)
                        {
                            int cs = baseS + (si < remS ? 1 : 0);
                            if (cs > 0)
                                sweepRows.Add(((byte)(cs & 0xFF), delta1));
                            if (si < nSegs - 1)
                            {
                                int ch = baseH + (si < remH ? 1 : 0);
                                if (ch > 0)
                                    sweepRows.Add(((byte)(Math.Min(127, ch) & 0xFF), 0x00));
                            }
                        }
                        reachedC = targetC;
                    }
                }

                if (reachedC != targetC)
                    sweepRows.Add((0x00, (byte)(targetC & 0xFF)));

                string sweepKey = string.Join(";", sweepRows.Select(x => $"{x.L:X2}:{x.R:X2}"));
                var ck = (fromC, sweepKey, loopDst);
                if (ftBreathCache.TryGetValue(ck, out int cached))
                    return cached;
                if (ftLRef.Count + sweepRows.Count + 2 >= 252)
                    return 0;

                int bPtr = ftLRef.Count + 1;
                ftLRef.Add(0x00);
                ftRRef.Add((byte)(fromC & 0xFF));
                foreach (var (swL, swR) in sweepRows)
                {
                    ftLRef.Add(swL);
                    ftRRef.Add(swR);
                }
                ftLRef.Add(0xFF);
                ftRRef.Add((byte)(loopDst & 0xFF));
                ftBreathCache[ck] = bPtr;
                return bPtr;
            }

            int prevBBase = totalRows > 0 ? secFpByRow[0] : 0;
            var initInfoB = prevBBase > 0 ? ParseFtProg(prevBBase) : null;
            int curBC = initInfoB is not null ? initInfoB.Cutoff : -1;
            int lastBR = -24;

            for (int r = 8; r < totalRows - 8; r++)
            {
                int baseFp = secFpByRow[r];
                if (baseFp <= 0)
                {
                    prevBBase = 0;
                    curBC = -1;
                    continue;
                }
                var infoCur = ParseFtProg(baseFp);
                if (infoCur is null || infoCur.Mode is not (0x90 or 0xB0))
                {
                    prevBBase = baseFp;
                    curBC = -1;
                    continue;
                }
                int baseC = infoCur.Cutoff;
                int baseRes = 0;
                if (baseFp != prevBBase || curBC < 0)
                {
                    if (baseFp != prevBBase && prevBBase > 0 && curBC >= 0 && secTransRows.Contains(r))
                    {
                        var prevInfoTr = ParseFtProg(prevBBase);
                        if (prevInfoTr is not null && curBC != prevInfoTr.SteadyCutoff)
                        {
                            int liveFadeFp = GetOrBuildFadeFp(prevBBase, baseFp, curBC);
                            if (liveFadeFp > 0)
                            {
                                foreach (int cTr in chipChArr)
                                {
                                    if (chRows[cTr][r].Cmd == 0x0A)
                                    {
                                        chRows[cTr][r].Data = (byte)liveFadeFp;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    prevBBase = baseFp;
                    curBC = baseC;
                }

                if (r - lastBR < Math.Max(16, barRows) || secTransRows.Any(trR => Math.Abs(r - trR) < 8))
                    continue;

                int halfW = Math.Max(4, barRows / 2);
                int wStart = Math.Max(0, r - halfW);
                int wEnd = Math.Min(totalRows, r + halfW + 1);
                double sumWin = 0.0;
                int cntWin = 0;
                for (int k = wStart; k < wEnd; k++)
                {
                    if (rowMelDyn[k] is { } dVal)
                    {
                        sumWin += dVal;
                        cntWin++;
                    }
                }
                if (cntWin == 0)
                    continue;

                double dAvg = sumWin / cntWin;
                double secMed = secMedDyn.GetValueOrDefault(getSecIdFn(r), dAvg);
                double dRel = dAvg - secMed;
                int wantStep = dRel >= 0.16 ? 2 : (dRel >= 0.09 ? 1 : (dRel <= -0.10 ? -1 : 0));
                if (baseRes >= 5)
                    wantStep = 0;

                int localStep, effMinC;
                if (is6581F)
                {
                    localStep = baseRes >= 4 ? stepSzF / 2 : stepSzF;
                    effMinC = Math.Min(minCF, baseC);
                }
                else
                {
                    localStep = Math.Max(1, Math.Min(stepSzF, PyMath.RoundToInt(baseC * (baseRes >= 4 ? 0.06 : 0.10))));
                    effMinC = Math.Min(baseC, Math.Max(minCF, PyMath.RoundToInt(baseC * 0.85)));
                }
                int effMaxC = Math.Max(maxCF, baseC);
                int targetC = Math.Max(effMinC, Math.Min(effMaxC, baseC + wantStep * localStep));
                if (targetC == curBC)
                    continue;

                int targetFp = GetBreathFp(baseFp, curBC, targetC);
                if (targetFp <= 0)
                    continue;

                var chOrder = chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= 0x60 && chRows[ck][r].Note <= 0xBC) ? 1 : 0);
                foreach (int cFp in chOrder)
                {
                    if (chRows[cFp][r].Cmd == 0 && !StartsPerNoteFilter(cFp, r))
                    {
                        chRows[cFp][r].Cmd = 0x0A;
                        chRows[cFp][r].Data = (byte)targetFp;
                        curBC = targetC;
                        lastBR = r;
                        breathRows.Add(r);
                        break;
                    }
                }
            }
        }

        if (hasAnyFp && totalRows >= 8 && ftLRef.Count < 235)
        {
            var ftRouteCache = new Dictionary<(int Mode, int NewResMask, int LoopDst), int>();
            var ftPluckCache = new Dictionary<(int StartC, int TicksP, byte DeltaP, int SnapC, int LoopDst), int>();

            int GetLoopDst(int baseFp)
            {
                if (baseFp < ftLRef.Count && ftLRef[baseFp] == 0x00)
                    return (baseFp + 1 < ftLRef.Count && ftLRef[baseFp + 1] != 0xFF) ? (baseFp + 2) : 0;
                return baseFp;
            }

            int GetRouteFp(int baseFp, int newMask)
            {
                var infoR = ParseFtProg(baseFp);
                if (infoR is null)
                    return 0;
                int loopDst = GetLoopDst(baseFp);
                int newResMask = (infoR.ResMask & 0xF0) | (newMask & 0x07);
                var ck = (infoR.Mode, newResMask, loopDst);
                if (ftRouteCache.TryGetValue(ck, out int cached))
                    return cached;
                if (ftLRef.Count >= 245)
                    return 0;
                int rPtr = ftLRef.Count + 1;
                ftLRef.Add((byte)(infoR.Mode & 0xFF)); ftLRef.Add(0xFF);
                ftRRef.Add((byte)(newResMask & 0xFF)); ftRRef.Add((byte)(loopDst & 0xFF));
                ftRouteCache[ck] = rPtr;
                return rPtr;
            }

            int GetPluckFp(int baseFp, int baseC, int effMaxC)
            {
                var infoP = ParseFtProg(baseFp);
                if (infoP is null || infoP.Mode is not (0x90 or 0xB0))
                    return 0;
                int startC = Math.Min(effMaxC, baseC + 18);
                int diffP = startC - baseC;
                if (diffP < 6)
                    return 0;
                int loopDst = GetLoopDst(baseFp);
                int ticksTarget = Math.Max(1, Math.Min(127, PyMath.RoundToInt(3.0 * msScale)));
                int ticksP, stepP;
                if (msScale == 1.0)
                {
                    ticksP = 3;
                    stepP = Math.Max(1, diffP / ticksP);
                }
                else if (msScale > 1.0)
                {
                    if (diffP <= ticksTarget * 1.5)
                    {
                        stepP = 1;
                        ticksP = Math.Min(127, diffP);
                    }
                    else
                    {
                        stepP = Math.Max(1, Math.Min(127, PyMath.RoundToInt(diffP / (double)ticksTarget)));
                        ticksP = Math.Max(1, Math.Min(127, diffP / stepP));
                    }
                }
                else
                {
                    ticksP = ticksTarget;
                    stepP = Math.Max(1, Math.Min(127, diffP / ticksP));
                }

                byte deltaP = (byte)((256 - stepP) & 0xFF);
                int reachedP = startC - ticksP * stepP;
                bool needSnap = reachedP != baseC;
                var ck = (startC, ticksP, deltaP, needSnap ? baseC : -1, loopDst);
                if (ftPluckCache.TryGetValue(ck, out int cached))
                    return cached;
                if (ftLRef.Count + (needSnap ? 4 : 3) >= 250)
                    return 0;

                int pPtr = ftLRef.Count + 1;
                ftLRef.Add(0x00); ftLRef.Add((byte)(ticksP & 0xFF));
                ftRRef.Add((byte)(startC & 0xFF)); ftRRef.Add(deltaP);
                if (needSnap)
                {
                    ftLRef.Add(0x00);
                    ftRRef.Add((byte)(baseC & 0xFF));
                }
                ftLRef.Add(0xFF);
                ftRRef.Add((byte)(loopDst & 0xFF));
                ftPluckCache[ck] = pPtr;
                return pPtr;
            }

            var activeMaskByRow = new int[totalRows];
            for (int r = 0; r < totalRows; r++)
            {
                int mask = 0;
                for (int idxL = 0; idxL < 3; idxL++)
                {
                    int cm = chipChArr[idxL];
                    var evM = chActiveEv[cm][r];
                    if (evM is not null && !GetExtraBool(evM, "is_reverb_echo"))
                        mask |= (1 << idxL);
                }
                activeMaskByRow[r] = mask;
            }

            var effectiveFpByRow = (int[])secFpByRow.Clone();
            int? overriddenMask = null;
            int lastRouteBase = -1;
            for (int r = 0; r < totalRows; r++)
            {
                int baseFp = secFpByRow[r];
                if (baseFp <= 0)
                {
                    overriddenMask = null;
                    lastRouteBase = -1;
                    continue;
                }
                var infoM = ParseFtProg(baseFp);
                if (infoM is null)
                    continue;
                if (baseFp != lastRouteBase)
                {
                    overriddenMask = null;
                    lastRouteBase = baseFp;
                }
                int baseMask = infoM.ResMask & 0x07;
                int actM = activeMaskByRow[r];
                if (secTransRows.Any(trR => Math.Abs(r - trR) < 4))
                    continue;

                if (overriddenMask is null)
                {
                    if (actM != 0 && (actM & baseMask) == 0)
                    {
                        int wEnd = Math.Min(totalRows, r + 16);
                        bool allExposed = (wEnd - r) >= 16;
                        if (allExposed)
                        {
                            for (int k = r; k < wEnd; k++)
                            {
                                if (activeMaskByRow[k] == 0 || (activeMaskByRow[k] & baseMask) != 0)
                                {
                                    allExposed = false;
                                    break;
                                }
                            }
                        }
                        if (allExposed)
                        {
                            int needMask = baseMask | actM;
                            int routeFp = GetRouteFp(baseFp, needMask);
                            if (routeFp > 0)
                            {
                                foreach (int cFp in chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= 0x60 && chRows[ck][r].Note <= 0xBC) ? 1 : 0))
                                {
                                    if (chRows[cFp][r].Cmd == 0 && !StartsPerNoteFilter(cFp, r))
                                    {
                                        chRows[cFp][r].Cmd = 0x0A;
                                        chRows[cFp][r].Data = (byte)routeFp;
                                        overriddenMask = needMask;
                                        for (int rk = r; rk < totalRows; rk++)
                                        {
                                            if (secFpByRow[rk] != baseFp)
                                                break;
                                            effectiveFpByRow[rk] = routeFp;
                                        }
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                else
                {
                    if (actM != 0 && (actM & baseMask) != 0)
                    {
                        foreach (int cFp in chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= 0x60 && chRows[ck][r].Note <= 0xBC) ? 1 : 0))
                        {
                            if (chRows[cFp][r].Cmd == 0 && !StartsPerNoteFilter(cFp, r))
                            {
                                chRows[cFp][r].Cmd = 0x0A;
                                chRows[cFp][r].Data = (byte)baseFp;
                                overriddenMask = null;
                                for (int rk = r; rk < totalRows; rk++)
                                {
                                    if (secFpByRow[rk] != baseFp)
                                        break;
                                    effectiveFpByRow[rk] = baseFp;
                                }
                                break;
                            }
                        }
                    }
                }
            }

            if (secFtMap is null)
            {
                bool is6581P = string.Equals(sidModel, "6581", StringComparison.Ordinal);
                int maxCP = is6581P ? 0xEC : 0xE4;
                int lastPluckR = -16;
                for (int r = 0; r < totalRows; r++)
                {
                    if (chRows[c2][r].Note < 0x60 || chRows[c2][r].Note > 0xBC)
                        continue;
                    if (StartsPerNoteFilter(c2, r))
                        continue;
                    if (r - lastPluckR < 6 ||
                        breathRows.Any(br => Math.Abs(r - br) < 12) ||
                        secTransRows.Any(trR => Math.Abs(r - trR) < 4))
                        continue;
                    int baseFp = effectiveFpByRow[r];
                    if (baseFp <= 0)
                        continue;
                    var infoP = ParseFtProg(baseFp);
                    if (infoP is null || infoP.Mode is not (0x90 or 0xB0))
                        continue;
                    var ev2P = chActiveEv[c2][r];
                    if (ev2P is null || GetExtraBool(ev2P, "is_reverb_echo") || GetExtraBool(ev2P, "is_drum"))
                        continue;
                    int effMaskP = infoP.ResMask & 0x07;
                    if ((effMaskP & 0x04) == 0)
                        continue;
                    bool bassOwnsFilter = effMaskP == 0x04;
                    bool melSilent = chActiveEv[c0][r] is null &&
                                     chActiveEv[c1][r] is null &&
                                     !(chRows[c0][r].Note >= 0x60 && chRows[c0][r].Note <= 0xBC) &&
                                     !(chRows[c1][r].Note >= 0x60 && chRows[c1][r].Note <= 0xBC);
                    bool exposedBassAccent = ev2P.Dyn >= 0.80 && melSilent;
                    if (!(bassOwnsFilter || exposedBassAccent))
                        continue;
                    int pluckFp = GetPluckFp(baseFp, infoP.Cutoff, Math.Max(maxCP, infoP.Cutoff));
                    if (pluckFp <= 0)
                        continue;
                    foreach (int cFp in chipRevTuple)
                    {
                        if (chRows[cFp][r].Cmd == 0 && !StartsPerNoteFilter(cFp, r))
                        {
                            chRows[cFp][r].Cmd = 0x0A;
                            chRows[cFp][r].Data = (byte)pluckFp;
                            lastPluckR = r;
                            break;
                        }
                    }
                }
            }
        }

        // Ensure Row 0 has up to TWO free FX slots so 0x0A, 0x0F, and 0x0D can all fire on Row 0:
        if (totalRows > 0)
        {
            foreach (int cBake in new[] { c0, c2, c1 })
            {
                if (chipChArr.Count(c => chRows[c][0].Cmd == 0) >= 2)
                    break;
                if (chRows[cBake][0].Cmd == 0x06 && chRows[cBake][0].Inst > 0)
                {
                    var usedSetB = new HashSet<int>();
                    foreach (var chX in chRows)
                        foreach (var rx in chX)
                            if (rx.Inst > 0) usedSetB.Add(rx.Inst);
                    if (usedSetB.Count < 63)
                    {
                        byte srArg = chRows[cBake][0].Data;
                        var cloneIns = instruments[chRows[cBake][0].Inst - 1].Clone();
                        cloneIns.Id = instruments.Count + 1;
                        cloneIns.Sr = srArg;
                        instruments.Add(cloneIns);
                        chRows[cBake][0].Inst = (byte)cloneIns.Id;
                        chRows[cBake][0].Cmd = 0;
                        chRows[cBake][0].Data = 0;
                    }
                }
            }
        }
    }
}
