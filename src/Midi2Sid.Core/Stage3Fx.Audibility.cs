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

public static partial class Stage3Fx
{
    private static readonly double[] SidRatePeriods =
    [
        9.0, 32.0, 63.0, 95.0, 149.0, 220.0, 267.0, 313.0,
        392.0, 977.0, 1954.0, 3126.0, 3907.0, 11720.0, 19532.0, 31251.0
    ];

    private static bool GetExtraBool(QuantizedEvent ev, string key) =>
        ev.Extra.TryGetValue(key, out object? val) && val is true;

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
                if (wp >= 1 && wp <= wtL.Count && (wtL[wp - 1] & 0xF0) == Gt2Constants.WaveNoise)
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

                if (nB >= Gt2Constants.NoteMin && nB <= Gt2Constants.NoteMax && insId > 0)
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
                        if (cmd == Gt2Constants.CmdSetSr)
                        {
                            curS = (cdata >> 4) & 0x0F;
                            curR = cdata & 0x0F;
                        }
                        curDyn = ev is not null ? ev.Dyn : 0.85;
                        counter = 255.0;
                        gateOn = true;
                        curPitch = (nB - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset;
                        curNoise = InstIsNoise(insId);
                        noteR1 = ev is not null ? ev.R1 : (r + 1);
                    }
                }
                else
                {
                    if (cmd == Gt2Constants.CmdSetSr)
                    {
                        curS = (cdata >> 4) & 0x0F;
                        curR = cdata & 0x0F;
                    }
                    if (nB == Gt2Constants.NoteKeyOff || (gateOn && ev is null && r >= noteR1))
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
}
