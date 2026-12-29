namespace ChipForge.Core;

public static partial class Stage3Fx
{
    public static readonly double[] SidRelSecTable =
    [
        0.006, 0.024, 0.048, 0.072, 0.114, 0.168, 0.204, 0.240,
        0.300, 0.750, 1.500, 2.400, 3.000, 9.000, 15.000, 24.000
    ];

    public static readonly HashSet<byte> RingmodLocalBlockingFx =
    [
        Gt2Constants.CmdPortaUp,
        Gt2Constants.CmdPortaDown,
        Gt2Constants.CmdTonePorta,
        Gt2Constants.CmdVibrato,
        Gt2Constants.CmdSetAd,
        Gt2Constants.CmdSetSr,
    ];

    public static readonly HashSet<byte> RingmodGlobalSafeFx =
    [
        Gt2Constants.CmdNone,
        Gt2Constants.CmdSetFilterPtr,
        Gt2Constants.CmdSetMasterVol,
        Gt2Constants.CmdFunkTempo,
        Gt2Constants.CmdSetTempo,
    ];

    public static readonly HashSet<int> RingmodFusedSkipInsts = [36, 37, 38, 48, 49, 69, 71];

    public const int Gt2MaxPatternNoteIdx = 92;

    public const byte RingmodSilentAd = 0x00;
    public const byte RingmodSilentSr = 0x00;
    public const byte RingmodSilentGt = 0x81;
    public const byte RingmodSilentFw = Gt2Constants.WaveTest;
    public const byte RingmodSilentWave = Gt2Constants.WaveTri;
    public const byte RingmodCarrierWave = Gt2Constants.WaveTri | Gt2Constants.WaveRingMod | Gt2Constants.WaveGate;
    public const byte RingmodHybridWave = Gt2Constants.WavePulse | Gt2Constants.WaveTri | Gt2Constants.WaveRingMod | Gt2Constants.WaveGate;
    public const byte RingmodHumWave = Gt2Constants.WaveTri | Gt2Constants.WaveGate;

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

    public static List<(byte W, byte R)> BuildRingmodCarrierWtRows(
        double malletPingSec = 0.0,
        double effFps = GmPrograms.PalFps,
        byte carrierWave = RingmodCarrierWave,
        bool noiseAttack = false)
    {
        var rows = new List<(byte W, byte R)>();
        if (noiseAttack)
        {
            rows.Add((Gt2Constants.WaveNoise | Gt2Constants.WaveGate, 0xCA));
            rows.Add((carrierWave, 0x00));
            return rows;
        }
        if (malletPingSec > 0.0)
        {
            int pingFrames = Math.Max(1, MusicMath.RoundToInt(malletPingSec * effFps));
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
        int maxRelLookback = Math.Max(2, Math.Min(16, MusicMath.RoundToInt(0.80 / effSpr)));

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
            if (ev is not null && !ev.IsReverbEcho && !ev.IsRingmodMod)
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
                    bool isNoteRow = prevNote >= Gt2Constants.NoteMin && prevNote <= Gt2Constants.NoteMax && !plannedModOwner.ContainsKey((vIdx, kPrev));
                    if ((evPrev is not null && !evPrev.IsRingmodMod) || isNoteRow)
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
                if ((rowV.Note >= Gt2Constants.NoteMin && rowV.Note <= Gt2Constants.NoteMax) ||
                    rowV.Note is Gt2Constants.NoteKeyOff or Gt2Constants.NoteKeyOn ||
                    rowV.Inst != 0)
                    return false;
                if (k == spanR0 && !RingmodGlobalSafeFx.Contains(rowV.Cmd))
                    return false;
                if (k > spanR0 && RingmodLocalBlockingFx.Contains(rowV.Cmd))
                    return false;
            }
            return true;
        }

        int numCh = chRows.Length;
        var mutableInsts = instruments as List<InstrumentDef>;
        var srBakeCache = new Dictionary<(int SrcId, byte Sr), int>();
        for (int r = 0; r < totalRows; r++)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                var rowC = chRows[ch][r];
                if (rowC.Note < Gt2Constants.NoteMin || rowC.Note > Gt2Constants.NoteMax || rowC.Inst <= 0)
                    continue;
                if (rowC.Cmd == Gt2Constants.CmdTonePorta)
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

                bool isClassicSlot = !srcDef.IsAutotunedMelodic && !srcDef.IsAutotunedPerc && string.IsNullOrEmpty(srcDef.SidFontEntryId);
                if (srcDef.IsChord || srcDef.IsRingmodCarrier || srcDef.IsRingmodModulator
                    || (isClassicSlot && RingmodFusedSkipInsts.Contains(srcInst))
                    || (atRmVar is null && !isClassicSlot))
                    continue;

                bool isPresetHarm = bellProg is { } bp && RingmodPresetHarmonicProfiles.ContainsKey(bp);
                if (isPresetHarm)
                    harmonicTotalCounts[(ch, srcInst)] = harmonicTotalCounts.GetValueOrDefault((ch, srcInst)) + 1;

                int modV = DualSid.RingmodModulatorOf(ch);
                int rEnd = Math.Min(totalRows, Math.Max(noteR1, r + 2));
                for (int kNext = r + 1; kNext < rEnd; kNext++)
                {
                    if (chRows[ch][kNext].Note >= Gt2Constants.NoteMin && chRows[ch][kNext].Note <= Gt2Constants.NoteMax)
                    {
                        rEnd = kNext;
                        break;
                    }
                }

                double cDyn = chActiveEv[ch][r]?.Dyn ?? 0.85;
                int cPitch = (rowC.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset;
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
                        if (k > r && (chRows[ch][k].Note is Gt2Constants.NoteKeyOff or Gt2Constants.NoteKeyOn || RingmodLocalBlockingFx.Contains(chRows[ch][k].Cmd)))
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
                    profileKey = $"at_rm_{cWave:x2}_{modSemitones:+0;-0;+0}_{pw12:x3}_{MusicMath.RoundToInt(malletPingSec * 1000)}";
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

                int carrierIdx = rowC.Note - Gt2Constants.NoteMin;
                if (modSemitones < 0 && carrierIdx < Math.Abs(modSemitones))
                    continue;
                int maxRel = malletPingSec > 0.0 ? 12 : 0;
                while (carrierIdx >= 12 && carrierIdx + maxRel > Gt2Constants.MaxFreqTableIndex)
                    carrierIdx -= 12;
                byte carrierGtNote = (byte)(Gt2Constants.NoteMin + carrierIdx);
                int modIdx = carrierIdx + modSemitones;
                while (modIdx > Gt2MaxPatternNoteIdx)
                    modIdx -= 12;
                modIdx = MusicMath.Clamp(modIdx, 0, Gt2MaxPatternNoteIdx);
                byte modGtNote = (byte)(Gt2Constants.NoteMin + modIdx);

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

        if (usedInstsNow.Count + 2 > byte.MaxValue || instruments.Count + 2 > byte.MaxValue)
            return 0;

        int AppendWt(IEnumerable<(byte W, byte R)> rows)
        {
            int startPtr = wtL.Count + 1;
            foreach (var (lw, rw) in rows)
            {
                wtL.Add(lw);
                wtR.Add(rw);
            }
            wtL.Add(Gt2Constants.TableEndJump);
            wtR.Add(0x00);
            return startPtr;
        }

        int AllocPw(int pwVal)
        {
            if (pwVal <= 0)
                return 0;
            var ptL = tables.PtL;
            var ptR = tables.PtR;
            int pPtr = ptL.Count + 1;
            ptL.Add((byte)(0x80 | ((pwVal >> 8) & 0x0F)));
            ptR.Add((byte)(pwVal & 0xFF));
            ptL.Add(Gt2Constants.TableEndJump);
            ptR.Add(0x00);
            return pPtr;
        }

        int modSpeedPtr = 0;
        var stL = tables.StL;
        var stR = tables.StR;
        if (stL.Count < Gt2Constants.MaxTableRows)
        {
            int shiftAdd = msScale > 1.0 ? MusicMath.RoundToInt(Math.Log2(msScale)) : 0;
            int vibCmp = Math.Max(4, Math.Min(0x7E, MusicMath.RoundToInt(0x0A * msScale) & 0xFE));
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
                if (instSlotsUsed + 1 > byte.MaxValue || instruments.Count >= byte.MaxValue)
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
                }

                var wtK = (cand.ProfileKey, effWave, cand.NoiseAtt);
                if (!carrierWtCache.TryGetValue(wtK, out int carrierWp))
                {
                    var cWtRows = BuildRingmodCarrierWtRows(cand.MalletPingSec, effFps, effWave, cand.NoiseAtt);
                    carrierWp = AppendWt(cWtRows);
                    carrierWtCache[wtK] = carrierWp;
                }

                var srcDef = instruments[cand.SrcInst - 1];
                var cIns = srcDef.Clone();
                cIns.Id = instruments.Count + 1;
                string baseNm = string.IsNullOrEmpty(srcDef.Name) ? "Bell" : srcDef.Name;
                cIns.Name = baseNm + " RM";
                cIns.WtPtr = carrierWp;
                cIns.PtPtr = effPwPtr;
                cIns.FtPtr = 0;
                cIns.StPtr = 0;
                cIns.VibDelay = 0;
                cIns.FirstWave = ((srcDef.GateTimer & Gt2Constants.GateTimerNoHardRestart) != 0 || srcDef.FirstWave == Gt2Constants.TableEndJump)
                    ? srcDef.FirstWave
                    : Gt2Constants.FirstWaveTestGate;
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
                if (chRows[origCh][r].Cmd == Gt2Constants.CmdSetSr && chRows[targetCh][r].Cmd == Gt2Constants.CmdNone)
                {
                    chRows[targetCh][r].Cmd = chRows[origCh][r].Cmd;
                    chRows[targetCh][r].Data = chRows[origCh][r].Data;
                    chRows[origCh][r].Cmd = Gt2Constants.CmdNone;
                    chRows[origCh][r].Data = 0;
                }
                chRows[origCh][r].Note = Gt2Constants.NoteRest;
                chRows[origCh][r].Inst = 0;
                for (int k = r; k < noteR1; k++)
                {
                    chActiveEv[targetCh][k] = chActiveEv[origCh][k];
                    chActiveEv[origCh][k] = null;
                    chInstAt[origCh][k] = 0;
                }
                if (noteR1 < totalRows && chRows[origCh][noteR1].Note == Gt2Constants.NoteKeyOff && chRows[origCh][noteR1].Inst == 0)
                    chRows[origCh][noteR1].Note = Gt2Constants.NoteRest;
                if (noteR1 < totalRows && chActiveEv[targetCh][noteR1] is null && chRows[targetCh][noteR1].Note == Gt2Constants.NoteRest)
                    chRows[targetCh][noteR1].Note = Gt2Constants.NoteKeyOff;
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
                Pitch = (cand.ModGtNote - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset,
                Dyn = 0.0,
                IsRingmodMod = true,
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
        bool[][]? chTailRing = null,
        SongTables? tables = null,
        int multispeed = 1,
        double? secPerRow = null,
        IReadOnlyList<string>? chipModels = null,
        Action<string>? log = null)
    {
        int numCh = chRows.Length;
        var mutableInsts = instruments as List<InstrumentDef>;
        var srBakeCache = new Dictionary<(int SrcId, byte Sr), int>();
        bool hasExtraLayers = instruments.Any(ins => ins.ExtraLayers is { Count: > 0 });
        if ((numCh < 6 && !hasExtraLayers) || totalRows <= 0)
            return 0;

        bool hasAnyLayered = hasExtraLayers || instruments.Any(ins => ins.DualLayerInstId > 0);
        if (!hasAnyLayered)
            return 0;

        int numSids = Math.Max(1, numCh / 3);
        var detuneStCache = new Dictionary<(byte Cmd, byte Delta), int>();

        int ticksPerRow = Math.Max(2, (int)Math.Round(6.0 * (multispeed == 0 ? 0.5 : Math.Max(1, multispeed))));
        int portaTicks = Math.Max(1, ticksPerRow - 1);

        int? GetDetuneStPtr(byte cmd, float detuneCents, int midiPitch)
        {
            if (tables is null || Math.Abs(detuneCents) < 1.5f)
                return null;
            double hz = 440.0 * Math.Pow(2.0, (midiPitch - 69) / 12.0);
            double fWord = Math.Max(1.0, hz / 0.058725357);
            double ratio = Math.Pow(2.0, Math.Abs(detuneCents) / 1200.0) - 1.0;
            double totalDeltaF = fWord * ratio;
            // In GT2 STBL, StL = 0x00 is raw 16-bit frequency delta per tick (0x80 is calculated semitone-shift!).
            // Skip if even 1 SID freq unit/tick * portaTicks overshoots the target detune by > 1.5x.
            if (portaTicks > totalDeltaF * 1.5)
                return null;
            int deltaPerTick = Math.Clamp((int)Math.Round(totalDeltaF / portaTicks), 1, 25);
            byte dByte = (byte)deltaPerTick;
            if (detuneStCache.TryGetValue((cmd, dByte), out int cached))
                return cached;
            for (int i = 0; i < Math.Min(tables.StL.Count, tables.StR.Count); i++)
            {
                if (tables.StL[i] == 0x00 && tables.StR[i] == dByte)
                {
                    detuneStCache[(cmd, dByte)] = i + 1;
                    return i + 1;
                }
            }
            if (tables.StL.Count >= Gt2Constants.MaxTableRows)
                return null;
            tables.StL.Add(0x00);
            tables.StR.Add(dByte);
            int stPtr = tables.StL.Count;
            detuneStCache[(cmd, dByte)] = stPtr;
            return stPtr;
        }

        int layeredNotes = 0;
        for (int r = 0; r < totalRows; r++)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                var rowC = chRows[ch][r];
                if (rowC.Note < Gt2Constants.NoteMin || rowC.Note > Gt2Constants.NoteMax)
                    continue;
                int srcId = rowC.Inst > 0 ? rowC.Inst : chInstAt[ch][r];
                if (srcId <= 0 || srcId > instruments.Count)
                    continue;
                var srcDef = instruments[srcId - 1];
                IReadOnlyList<ExtraVoiceLayerSpec>? layerSpecs = srcDef.ExtraLayers is { Count: > 0 } el
                    ? el
                    : (srcDef.DualLayerInstId >= 1 && srcDef.DualLayerInstId <= instruments.Count && numCh >= 6
                        ? [new ExtraVoiceLayerSpec(srcDef.DualLayerInstId, CrossChip: false)]
                        : null);
                if (layerSpecs is null)
                    continue;

                var ev = chActiveEv[ch][r];
                if (ev is null ||
                    ev.IsDrum ||
                    ev.IsReverbEcho ||
                    ev.IsRingmodMod ||
                    ev.IsLayerSecondary)
                    continue;

                int r1 = Math.Min(totalRows, Math.Max(r + 1, ev.R1));
                for (int kNx = r + 1; kNx < r1; kNx++)
                {
                    if (chRows[ch][kNx].Note >= Gt2Constants.NoteMin && chRows[ch][kNx].Note <= Gt2Constants.NoteMax)
                    {
                        r1 = kNx;
                        break;
                    }
                }
                if (r1 <= r)
                    continue;

                int ownChip = DualSid.SidChipOf(ch);
                double cDyn = ev.Dyn;
                double cDb = 20.0 * Math.Log10(Math.Max(1e-4, cDyn));
                int cPitch = ev.Pitch > 0 ? ev.Pitch : ((rowC.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset);

                bool IsChannelFreeForLayer(int cb)
                {
                    if (cb == ch || cb < 0 || cb >= numCh)
                        return false;
                    for (int k = r; k < r1; k++)
                    {
                        if (chActiveEv[cb][k] is not null)
                            return false;
                        var rkB = chRows[cb][k];
                        if ((rkB.Note >= Gt2Constants.NoteMin && rkB.Note <= Gt2Constants.NoteMax)
                            || rkB.Note is Gt2Constants.NoteKeyOff or Gt2Constants.NoteKeyOn
                            || rkB.Inst != 0)
                            return false;
                        if (k == r && rkB.Cmd != Gt2Constants.CmdNone)
                            return false;
                        if (chTailRing is not null && chTailRing[cb][k])
                        {
                            if (audibilityMap is null || !audibilityMap.IsMasked(cb, k, cDb, cPitch))
                                return false;
                        }
                        else if (k == r && audibilityMap is not null)
                        {
                            if (!audibilityMap.IsMasked(cb, k, cDb, cPitch))
                                return false;
                        }
                    }
                    return true;
                }

                var usedChips = new HashSet<int> { ownChip };
                foreach (var spec in layerSpecs)
                {
                    if (spec.InstId < 1 || spec.InstId > instruments.Count)
                        continue;

                    var candChs = new List<int>(numCh);
                    if (spec.CrossChip && numSids >= 2)
                    {
                        int prefChip = (ownChip + Math.Max(1, spec.TargetChipOffset)) % numSids;
                        var chipOrder = new List<int>(numSids) { prefChip };
                        for (int ci = 0; ci < numSids; ci++)
                        {
                            if (ci != prefChip && ci != ownChip)
                                chipOrder.Add(ci);
                        }
                        foreach (int ci in chipOrder)
                        {
                            if (usedChips.Contains(ci))
                                continue;
                            var (cc0, cc1, cc2) = DualSid.ChipChannels(ci);
                            foreach (int c in new[] { cc0, cc1, cc2 })
                            {
                                if (c < numCh)
                                    candChs.Add(c);
                            }
                        }
                    }
                    else
                    {
                        var (cc0, cc1, cc2) = DualSid.ChipChannels(ownChip);
                        foreach (int c in new[] { cc0, cc1, cc2 })
                        {
                            if (c != ch && c < numCh)
                                candChs.Add(c);
                        }
                        if (numSids >= 2)
                        {
                            for (int ci = 0; ci < numSids; ci++)
                            {
                                if (ci == ownChip) continue;
                                var (oc0, oc1, oc2) = DualSid.ChipChannels(ci);
                                foreach (int c in new[] { oc0, oc1, oc2 })
                                {
                                    if (c < numCh)
                                        candChs.Add(c);
                                }
                            }
                        }
                    }

                    var bDef = instruments[spec.InstId - 1];
                    double effSecPerRow = secPerRow is > 0.0 && double.IsFinite(secPerRow.Value)
                        ? secPerRow.Value
                        : ticksPerRow / (50.0 * (multispeed == 0 ? 0.5 : Math.Max(1, multispeed)));
                    double gateDurSec = Math.Max(0.0, (r1 - r) * effSecPerRow);
                    int bA = (bDef.Ad >> 4) & 0x0F;
                    int bD = bDef.Ad & 0x0F;
                    int bBaseS = bDef.BaseS;
                    int bBaseR = bDef.BaseR;
                    var (tailAd, tailSr) = tables is not null
                        ? FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(bDef, tables)
                        : (bDef.Ad, bDef.Sr);
                    double ownTailSec = FilterMaskAndCoherencePrimitives.EstimateSidReleaseTailSec(
                        (tailAd >> 4) & 0x0F,
                        tailAd & 0x0F,
                        (tailSr >> 4) & 0x0F,
                        tailSr & 0x0F,
                        gateDurSec);
                    int ownTailRows = ownTailSec > 0.0
                        ? Math.Min(totalRows - r1, (int)Math.Ceiling(ownTailSec / Math.Max(0.002, effSecPerRow)))
                        : 0;
                    byte curMode = 0;
                    int curCut = -1;
                    byte curRes = 0;
                    bool curSweep = false;
                    bool layerHasFilter = tables is not null
                        && FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, bDef.FtPtr)
                        && TryGetFilterHardwareProps(tables, bDef.FtPtr, out curMode, out curCut, out curRes, out curSweep)
                        && (curMode & 0x70) != 0;
                    bool LayerConflictsWithChip(int cbCand)
                    {
                        if (!layerHasFilter || tables is null)
                            return false;
                        int candChip = DualSid.SidChipOf(cbCand);
                        bool candIs6581 = chipModels is not null && candChip < chipModels.Count
                            && DualSid.Is6581(chipModels[candChip]);
                        int scanEnd = Math.Min(totalRows, r1 + ownTailRows);
                        var (cc0, cc1, cc2) = DualSid.ChipChannels(candChip);
                        for (int vi = 0; vi < 3; vi++)
                        {
                            int oc = vi == 0 ? cc0 : (vi == 1 ? cc1 : cc2);
                            if (oc == cbCand || oc < 0 || oc >= numCh)
                                continue;
                            for (int k = r; k < scanEnd; k++)
                            {
                                // Once the candidate channel retriggers after r1, this sub-layer's release tail is silenced.
                                if (k >= r1 && (chActiveEv[cbCand][k] is not null
                                    || chRows[cbCand][k].Inst > 0
                                    || chRows[cbCand][k].Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn))
                                {
                                    break;
                                }
                                int oInstId = chRows[oc][k].Inst > 0 ? chRows[oc][k].Inst : chInstAt[oc][k];
                                if (oInstId == 0 && chTailRing is not null && chTailRing[oc][k])
                                {
                                    // Follow the physical ADSR release tail back to the sounding instrument.
                                    for (int t = k - 1; t >= 0; t--)
                                    {
                                        int prevId = chRows[oc][t].Inst > 0 ? chRows[oc][t].Inst : chInstAt[oc][t];
                                        if (prevId > 0)
                                        {
                                            oInstId = prevId;
                                            break;
                                        }
                                    }
                                }
                                if (oInstId < 1 || oInstId > instruments.Count || oInstId == spec.InstId)
                                    continue;
                                var oDef = instruments[oInstId - 1];
                                if (!FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, oDef.FtPtr))
                                    continue;
                                if (!TryGetFilterHardwareProps(tables, oDef.FtPtr, out byte oMode, out int oCut, out byte oRes, out bool oSweep))
                                    continue;
                                if ((oMode & 0x70) == 0)
                                    continue;
                                if (!FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                        curMode, curCut, curRes, curSweep,
                                        oMode, oCut, oRes, oSweep,
                                        maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: candIs6581))
                                {
                                    return true;
                                }
                            }
                        }
                        return false;
                    }

                    int? chosenB = null;
                    foreach (int cb in candChs)
                    {
                        if (!IsChannelFreeForLayer(cb))
                            continue;
                        if (!layerHasFilter || !LayerConflictsWithChip(cb))
                        {
                            chosenB = cb;
                            break;
                        }
                    }

                    if (chosenB is not { } cbChosen)
                        continue;
                    int transposeSemis = (int)Math.Round(spec.DetuneCents / 100.0f);
                    float microDetuneCents = spec.DetuneCents - transposeSemis * 100.0f;
                    int rawLayerPitch = cPitch + transposeSemis;
                    // Never clamp an out-of-range sub-layer onto MIDI 12/107 (which breaks negative-octave + WT
                    // remainder cancellation into dissonant +2/+6 intervals); skip unplayable sub-layer notes cleanly.
                    if (rawLayerPitch < Gt2Constants.MidiNoteOffset || rawLayerPitch > 107)
                        continue;
                    int layerPitch = rawLayerPitch;
                    int bNote = MidiParser.MidiPitchToGt(layerPitch, instMaxWtRel.GetValueOrDefault(spec.InstId, 0));

                    double layerGain = Math.Clamp(spec.LayerVol, (byte)1, (byte)15) / 15.0;
                    // On shared-$D418 (VOL=15) hardware, Sustain scaling only attenuates the post-Decay plateau;
                    // Attack and Decay always sweep through 0xFF (full chip master volume). Simulate the continuous
                    // MOS ADSR envelope through a 100 ms Zwicker loudness-integration window and skip the layer if
                    // shared-$D418 hardware overshoots the tuned layer_vol target by > 6 dB (4x integrated energy).
                    if (spec.LayerVol < 15)
                    {
                        double evDurSec = Math.Max(0.02, (r1 - r) * effSecPerRow);
                        int scSHw = bBaseS > 0 ? Math.Max(1, Math.Min(bBaseS, (int)Math.Round(bBaseS * layerGain))) : 0;
                        double attSec = FilterMaskAndCoherencePrimitives.SidAttackSecTable[bA];
                        double decTotalSec = SidRelSecTable[bD];
                        double maxExcessRatio = ComputeSharedVolOvershootRatio(attSec, decTotalSec, bBaseS, scSHw, layerGain, evDurSec);
                        if (maxExcessRatio > 4.0)
                            continue;
                    }

                    if (spec.CrossChip)
                        usedChips.Add(DualSid.SidChipOf(cbChosen));

                    chRows[cbChosen][r].Note = (byte)bNote;
                    chRows[cbChosen][r].Inst = (byte)spec.InstId;

                    double effDyn = cDyn * layerGain;
                    int scaledSr = -1;
                    if (bBaseS >= 2 && effDyn < 0.92)
                    {
                        int scS = Math.Max(1, Math.Min(bBaseS, (int)(bBaseS * effDyn + 0.5)));
                        if (scS < bBaseS)
                            scaledSr = (scS << 4) | bBaseR;
                    }

                    bool hasDetune = Math.Abs(microDetuneCents) >= 1.5f;
                    byte detCmd = microDetuneCents > 0 ? Gt2Constants.CmdPortaUp : Gt2Constants.CmdPortaDown;
                    int? detStPtrOpt = hasDetune ? GetDetuneStPtr(detCmd, microDetuneCents, layerPitch) : null;

                    if (scaledSr >= 0)
                    {
                        if (detStPtrOpt is not null && mutableInsts is not null)
                        {
                            var bakeKey = (spec.InstId, (byte)scaledSr);
                            if (!srBakeCache.TryGetValue(bakeKey, out int bakedId) && mutableInsts.Count < byte.MaxValue)
                            {
                                var clone = bDef.Clone();
                                clone.Id = mutableInsts.Count + 1;
                                clone.Sr = (byte)scaledSr;
                                clone.AutoVariantRule = null;
                                clone.DualLayerInstId = 0;
                                clone.ExtraLayers = null;
                                clone.BakedFromInstId = bDef.BakedFromInstId > 0 ? bDef.BakedFromInstId : spec.InstId;
                                mutableInsts.Add(clone);
                                bakedId = clone.Id;
                                srBakeCache[bakeKey] = bakedId;
                            }
                            if (bakedId > 0)
                            {
                                chRows[cbChosen][r].Inst = (byte)bakedId;
                                scaledSr = -1;
                            }
                        }
                        if (scaledSr >= 0 && chRows[cbChosen][r].Cmd == Gt2Constants.CmdNone)
                        {
                            chRows[cbChosen][r].Cmd = Gt2Constants.CmdSetSr;
                            chRows[cbChosen][r].Data = (byte)scaledSr;
                        }
                    }

                    if (detStPtrOpt is { } detStPtr)
                    {
                        if (chRows[cbChosen][r].Cmd == Gt2Constants.CmdNone)
                        {
                            chRows[cbChosen][r].Cmd = detCmd;
                            chRows[cbChosen][r].Data = (byte)detStPtr;
                        }
                        else if (r + 1 < r1
                            && chRows[cbChosen][r + 1].Cmd == Gt2Constants.CmdNone
                            && (r + 2 >= r1 || chRows[cbChosen][r + 2].Cmd == Gt2Constants.CmdNone))
                        {
                            chRows[cbChosen][r + 1].Cmd = detCmd;
                            chRows[cbChosen][r + 1].Data = (byte)detStPtr;
                        }
                    }

                    if (r1 < totalRows && chActiveEv[cbChosen][r1] is null && chRows[cbChosen][r1].Note == Gt2Constants.NoteRest)
                        chRows[cbChosen][r1].Note = Gt2Constants.NoteKeyOff;

                    var layerEv = new QuantizedEvent
                    {
                        R0 = r,
                        R1 = r1,
                        Pitch = layerPitch,
                        Dyn = effDyn,
                        Prog = ev.Prog,
                        Progs = [.. ev.Progs],
                        Pb = ev.Pb,
                        PbCurve = ev.PbCurve,
                        PortaTime = ev.PortaTime,
                        PortaSourceNote = ev.PortaSourceNote,
                        IsLayerSecondary = true,
                        PrimaryChannel = ch,
                        ParentEvent = ev,
                    };
                    for (int k = r; k < r1; k++)
                    {
                        chActiveEv[cbChosen][k] = layerEv;
                        chInstAt[cbChosen][k] = spec.InstId;
                    }
                    layeredNotes++;
                }
            }
        }

        if (layeredNotes > 0)
            log?.Invoke($"  [Dual-Voice Layering] {layeredNotes} notes dynamically layered onto free SID voices.");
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
        bool[][]? chTailRing = null)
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
        // No 61-slot reserve needed now that FilterSovereignty clones up to byte.MaxValue (TablePruner compacts >63 at .sng export).
        int usedInstCnt = usedInsts.Count;
        if (usedInstCnt >= byte.MaxValue || instruments.Count >= byte.MaxValue)
            return 0;

        barRows = Math.Max(4, barRows > 0 ? barRows : 16);
        int beatRows = Math.Max(2, barRows / 4);
        int delay = Math.Max(1, Math.Min(3, MusicMath.RoundToInt(0.14 / Math.Max(0.03, secPerRow > 0.0 ? secPerRow : 0.10))));
        int minEchoGap = Math.Max(8, barRows / 2);

        var echoCloneCache = new Dictionary<int, int>();

        int GetOrCreateEchoInst(int srcId)
        {
            if (echoCloneCache.TryGetValue(srcId, out int cached))
                return cached;
            if (usedInstCnt + echoCloneCache.Count >= byte.MaxValue || instruments.Count >= byte.MaxValue)
                return 0;

            var srcDef = instruments[srcId - 1];
            int baseA = (srcDef.Ad >> 4) & 0x0F;
            int baseD = srcDef.Ad & 0x0F;
            int baseS = srcDef.BaseS;
            int baseR = srcDef.BaseR;
            // Faithfully clone the source timbre and attenuate sustain/decay/release without collapsing short plucks to 6 ms clicks.
            int echoD = (baseS < 4 && baseD >= 3) ? baseD - 1 : baseD;
            int echoS = baseS > 0 ? Math.Clamp(MusicMath.RoundToInt(baseS * 0.45), 1, baseS) : 0;
            int echoR = Math.Min(baseR, 7);

            var echoIns = srcDef.Clone();
            int echoId = instruments.Count + 1;
            echoIns.Id = echoId;
            string baseNm = string.IsNullOrEmpty(srcDef.Name) ? "Echo" : srcDef.Name;
            echoIns.Name = baseNm + " Hal";
            echoIns.Ad = (byte)((baseA << 4) | echoD);
            echoIns.Sr = (byte)((echoS << 4) | echoR);
            echoIns.StPtr = 0;
            echoIns.VibDelay = 0;
            echoIns.DualLayerInstId = 0;
            echoIns.ExtraLayers = null;
            echoIns.AutoVariantRule = null;
            echoIns.BakedFromInstId = srcDef.BakedFromInstId > 0 ? srcDef.BakedFromInstId : srcId;
            echoIns.IsMelodicClone = true;

            instruments.Add(echoIns);
            instMaxWtRel[echoId] = instMaxWtRel.GetValueOrDefault(srcId, 0);
            echoCloneCache[srcId] = echoId;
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
                if (chRows[0][r].Note >= Gt2Constants.NoteMin && chRows[0][r].Note <= Gt2Constants.NoteMax)
                    leadCh = 0;
            }
            else
            {
                for (int cL = 0; cL < numChR; cL++)
                {
                    if (chRows[cL][r].Note >= Gt2Constants.NoteMin && chRows[cL][r].Note <= Gt2Constants.NoteMax &&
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
            if (instruments[srcId - 1].IsChord ||
                instruments[srcId - 1].IsPercussion)
                continue;

            var ev0 = chActiveEv[lCh][r];
            if (ev0 is null ||
                ev0.IsDrum ||
                ev0.IsLayerSecondary ||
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
                        if (evH is not null && !evH.IsDrum)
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
                        chRows[ec][k].Note == Gt2Constants.NoteRest &&
                        chRows[ec][k].Inst == 0 &&
                        chRows[ec][k].Cmd == Gt2Constants.CmdNone)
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
                    int echoInstId = GetOrCreateEchoInst(srcId);
                    if (echoInstId <= 0)
                        break;
                    int echoLen = Math.Min(4, maxEchoLen);
                    int gtEcho = MidiParser.MidiPitchToGt(ev0.Pitch, instMaxWtRel.GetValueOrDefault(echoInstId, 0));
                    chRows[ec][echoR0].Note = (byte)gtEcho;
                    chRows[ec][echoR0].Inst = (byte)echoInstId;
                    chRows[ec][echoR0 + echoLen - 1].Note = Gt2Constants.NoteKeyOff;
                    var echoEv = new QuantizedEvent
                    {
                        R0 = echoR0,
                        R1 = echoR0 + echoLen - 1,
                        Pitch = ev0.Pitch,
                        Dyn = ev0.Dyn * 0.45,
                        Progs = [.. ev0.Progs],
                        IsReverbEcho = true,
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

    /// <summary>
    /// Computes the peak ratio of hardware shared-$D418 (VOL=15) integrated energy to desired
    /// <paramref name="layerGain"/>-scaled energy through a 100 ms Zwicker loudness-integration window.
    /// Uses continuous MOS Attack and Decay ramps without step cutoffs on attack, decay, or note duration.
    /// </summary>
    private static double ComputeSharedVolOvershootRatio(
        double attSec,
        double decTotalSec,
        int baseS,
        int hwS,
        double layerGain,
        double evDurSec)
    {
        static double SampleMosEnv(double t, double att, double decTotal, int sustainNibble)
        {
            double sLvl = sustainNibble / 15.0;
            if (att > 1e-6 && t < att)
                return t / att;
            if (sLvl >= 1.0 || decTotal <= 1e-6)
                return 1.0;
            double td = Math.Max(0.0, t - att);
            // Continuous exponential decay scaled to match MOS 6581/8580 full-range 255->0 duration.
            double rate = 4.605170185988091 / decTotal; // ln(100) / T_full
            return sLvl + (1.0 - sLvl) * Math.Exp(-rate * td);
        }

        double horizon = Math.Min(evDurSec, Math.Max(0.10, attSec + decTotalSec));
        int steps = Math.Clamp((int)Math.Ceiling(horizon / 0.005), 16, 200);
        double dt = horizon / steps;
        double alpha = 1.0 - Math.Exp(-dt / 0.10); // 100 ms Zwicker temporal integration constant
        double eHw = 0.0;
        double eWant = 0.0;
        double maxRatio = 1.0;
        double gainSq = layerGain * layerGain;
        for (int i = 0; i < steps; i++)
        {
            double t = (i + 0.5) * dt;
            double envHw = SampleMosEnv(t, attSec, decTotalSec, hwS);
            double envWant = SampleMosEnv(t, attSec, decTotalSec, baseS);
            eHw += alpha * (envHw * envHw - eHw);
            eWant += alpha * (gainSq * envWant * envWant - eWant);
            if (eWant > 1e-9)
            {
                double r = eHw / eWant;
                if (r > maxRatio)
                    maxRatio = r;
            }
        }
        return maxRatio;
    }
}
