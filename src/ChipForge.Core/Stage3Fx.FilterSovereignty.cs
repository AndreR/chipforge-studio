using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public static partial class Stage3Fx
{
    public readonly record struct DryTwinFallback(int DryInstId, double FilterDeprivationCost);

    private sealed record FtProgInfo(int Mode, int ResMask, int Cutoff, int SteadyCutoff, int ContPtr);

    private static bool IsSubLayerInstName(string? name) =>
        name is { Length: >= 4 } && name[0] == 'S' && name[1] == 'L' && name[2] is >= '1' and <= '9' && name[3] == ' ';

    private static (HashSet<int> SubLayerIds, HashSet<int> DrumSubLayerIds) CollectSubLayerSets(IReadOnlyList<InstrumentDef> instruments)
    {
        var subLayerIds = new HashSet<int>();
        var drumSubLayerIds = new HashSet<int>();
        var primaryDrumIds = new HashSet<int>();
        foreach (var ins in instruments)
        {
            if (ins.DualLayerInstId > 0)
                subLayerIds.Add(ins.DualLayerInstId);
            if (ins.DrumLayerInstId > 0)
            {
                subLayerIds.Add(ins.DrumLayerInstId);
                if (ins.IsPercussion)
                    drumSubLayerIds.Add(ins.DrumLayerInstId);
            }
            if (ins.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in ins.ExtraLayers)
                {
                    if (ex.InstId <= 0)
                        continue;
                    subLayerIds.Add(ex.InstId);
                    if (ins.IsPercussion)
                        drumSubLayerIds.Add(ex.InstId);
                }
            }
            if (ins.IsPercussion && (ins.DrumLayerInstId > 0 || ins.ExtraLayers is { Count: > 0 } || !IsSubLayerInstName(ins.Name)))
                primaryDrumIds.Add(ins.Id);
        }
        // Never misclassify a legitimate primary drum as a companion if an InstId is shared.
        drumSubLayerIds.ExceptWith(primaryDrumIds);
        return (subLayerIds, drumSubLayerIds);
    }

    internal static bool TryGetFilterHardwareProps(
        SongTables tables,
        int fpPtr,
        out byte mode,
        out int cutoff,
        out byte res,
        out bool hasSweep)
    {
        mode = 0;
        cutoff = -1;
        res = 0;
        hasSweep = false;
        var ftLRef = tables.FtL;
        var ftRRef = tables.FtR;
        if (fpPtr < 1 || fpPtr > ftLRef.Count || fpPtr > ftRRef.Count)
            return false;
        int idx = fpPtr - 1;
        if (ftLRef[idx] < 0x80 || ftLRef[idx] == Gt2Constants.TableEndJump)
            return false;

        mode = (byte)(ftLRef[idx] & 0xF0);
        res = (byte)((ftRRef[idx] >> 4) & 0x0F);
        int cur = idx + 1;
        int steps = 0;
        var seen = new HashSet<int>();
        while (cur >= 0 && cur < ftLRef.Count && cur < ftRRef.Count && steps < 16 && seen.Add(cur))
        {
            byte fl = ftLRef[cur];
            byte fr = ftRRef[cur];
            if (fl == Gt2Constants.TableEndJump)
            {
                int jmpTarget = tables.GetFtJumpTarget(cur + 1);
                if (jmpTarget == 0 || jmpTarget > ftLRef.Count)
                    break;
                cur = jmpTarget - 1;
                continue;
            }
            if (fl == 0x00)
            {
                if (cutoff < 0)
                    cutoff = fr & 0xFF;
            }
            else if (fl < 0x80 && fr != 0)
            {
                hasSweep = true;
            }
            cur++;
            steps++;
        }
        if (cutoff < 0)
            cutoff = 0x7C;
        return true;
    }

    private static FtProgInfo? ParseFtProgFromTables(
        IReadOnlyList<byte> ftLRef,
        IReadOnlyList<byte> ftRRef,
        int fpPtr,
        IReadOnlyDictionary<int, int>? ftJumpTargets = null)
    {
        if (fpPtr < 1 || fpPtr > ftLRef.Count || fpPtr > ftRRef.Count)
            return null;
        int idx = fpPtr - 1;
        if (ftLRef[idx] < 0x80 || ftLRef[idx] == Gt2Constants.TableEndJump)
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
            byte fr = cur < ftRRef.Count ? ftRRef[cur] : (byte)0;
            if (fl == Gt2Constants.TableEndJump)
            {
                int jmpTarget = ftJumpTargets is not null && ftJumpTargets.TryGetValue(cur + 1, out int sym) ? sym : fr;
                if (jmpTarget == 0 || jmpTarget > ftLRef.Count)
                    break;
                cur = jmpTarget - 1;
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

    private static bool HasOpenNoteBefore(TrackerRow[] col, int rowIdx)
    {
        for (int r = rowIdx - 1; r >= 0; r--)
        {
            byte note = col[r].Note;
            if (note == Gt2Constants.NoteKeyOff)
                return false;
            if ((note >= Gt2Constants.NoteMin && note <= Gt2Constants.NoteMax) || note == Gt2Constants.NoteKeyOn)
                return true;
        }
        return false;
    }

    private static void ClearOrphanSubLayerRow(TrackerRow[] col, int rowIdx, bool preserveGateOff = false)
    {
        var cur = col[rowIdx];
        byte replacementNote = preserveGateOff
            && (cur.Note is (>= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax) or Gt2Constants.NoteKeyOn or Gt2Constants.NoteKeyOff)
            && HasOpenNoteBefore(col, rowIdx)
            ? Gt2Constants.NoteKeyOff
            : Gt2Constants.NoteRest;
        if (cur.Cmd == Gt2Constants.CmdSetFilterPtr)
        {
            col[rowIdx] = new TrackerRow
            {
                Note = replacementNote,
                Inst = 0,
                Cmd = cur.Cmd,
                Data = cur.Data,
            };
        }
        else
        {
            col[rowIdx] = new TrackerRow { Note = replacementNote };
        }
    }

    private static void RescaleCmdSetSrForDryTwin(
        ref TrackerRow row,
        InstrumentDef oldDef,
        InstrumentDef dryDef,
        List<InstrumentDef> instruments,
        Dictionary<(int DryInstId, byte Ad, byte Sr), int> drySrBakeCache,
        Func<int, InstrumentDef?>? findInst = null,
        Func<InstrumentDef, int>? allocateCloneId = null,
        Action<InstrumentDef>? onCloneCreated = null,
        double? evDyn = null,
        double? evDurSec = null)
    {
        if (dryDef.BaseS <= 0)
        {
            if (row.Cmd is Gt2Constants.CmdSetSr or Gt2Constants.CmdSetAd)
            {
                row.Cmd = Gt2Constants.CmdNone;
                row.Data = 0;
            }
            return;
        }

        InstrumentDef? LookupInst(int id)
        {
            if (id <= 0)
                return null;
            if (findInst is not null)
                return findInst(id);
            if (id <= instruments.Count && instruments[id - 1].Id == id)
                return instruments[id - 1];
            for (int i = 0; i < instruments.Count; i++)
            {
                if (instruments[i].Id == id)
                    return instruments[i];
            }
            return null;
        }

        int oldScaledS;
        int oldBaseS;
        if (row.Cmd == Gt2Constants.CmdSetSr)
        {
            oldScaledS = (row.Data >> 4) & 0x0F;
            oldBaseS = oldDef.BaseS;
        }
        else if (oldDef.BakedFromInstId > 0)
        {
            // `srCloneCache` / `mvSrBakeCache` already baked CmdSetSr into `oldDef.Sr` and cleared `row.Cmd`.
            // Walk the BakedFromInstId chain to the unscaled root so multi-hop bakes compute the true ratio.
            InstrumentDef? rootDef = oldDef;
            int curBaseId = oldDef.BakedFromInstId;
            Span<int> visited = stackalloc int[17];
            visited[0] = oldDef.Id;
            int visitedCount = 1;
            for (int hop = 0; hop < 16 && curBaseId > 0; hop++)
            {
                var nextDef = LookupInst(curBaseId);
                if (nextDef is null)
                    break;
                for (int vi = 0; vi < visitedCount; vi++)
                {
                    if (visited[vi] == nextDef.Id)
                    {
                        ClearStaleCmdSetAd(ref row);
                        return;
                    }
                }
                if (visitedCount < visited.Length)
                    visited[visitedCount++] = nextDef.Id;
                rootDef = nextDef;
                curBaseId = nextDef.BakedFromInstId;
            }
            if (rootDef.Id == oldDef.Id)
            {
                ClearStaleCmdSetAd(ref row);
                return;
            }
            oldScaledS = oldDef.BaseS;
            oldBaseS = rootDef.BaseS;
            if (oldBaseS <= 0 || oldScaledS >= oldBaseS)
            {
                ClearStaleCmdSetAd(ref row);
                return;
            }
        }
        else
        {
            if (row.Cmd == Gt2Constants.CmdSetAd)
            {
                row.Cmd = Gt2Constants.CmdNone;
                row.Data = 0;
            }
            return;
        }

        if (oldBaseS > 0)
        {
            double ratio = Math.Clamp(oldScaledS / (double)oldBaseS, 0.0, 1.0);
            if (evDyn is { } d && d > 0.0 && double.IsFinite(d))
                ratio = Math.Min(ratio, Math.Clamp(d, 0.0, 1.0));
            int newS = Math.Clamp((int)Math.Round(dryDef.BaseS * ratio), 1, dryDef.BaseS);
            if (newS < dryDef.BaseS)
            {
                byte newSr = (byte)((newS << 4) | dryDef.BaseR);
                int dryA = (dryDef.Ad >> 4) & 0x0F;
                int dryD = dryDef.Ad & 0x0F;
                int? tightenedD = (!dryDef.IsPercussion && !dryDef.IsChord && evDurSec is > 0.0)
                    ? ChannelAllocator.TryTightenSlowDecayForSustain(dryA, dryD, dryDef.BaseS, newS, evDurSec.Value)
                    : null;
                byte effAd = tightenedD is { } td ? (byte)((dryA << 4) | td) : dryDef.Ad;
                bool canWriteAdOrSr = row.Cmd == Gt2Constants.CmdSetSr
                    || row.Cmd == Gt2Constants.CmdSetAd
                    || (row.Cmd == Gt2Constants.CmdNone && row.Data == 0);
                if (tightenedD is null && canWriteAdOrSr)
                {
                    row.Cmd = Gt2Constants.CmdSetSr;
                    row.Data = newSr;
                    return;
                }
                // Bake `newSr` + tightened `effAd` into a cached DryTwin clone so both Sustain and Decay
                // are applied together on hardware without dropping `newSr` or overwriting a busy FX slot.
                var key = (dryDef.Id, effAd, newSr);
                if (!drySrBakeCache.TryGetValue(key, out int bakedId))
                {
                    var clone = dryDef.Clone();
                    int nextId = allocateCloneId is not null ? allocateCloneId(clone) : instruments.Count + 1;
                    if (nextId <= 0 || nextId > byte.MaxValue)
                    {
                        if (canWriteAdOrSr && tightenedD is not null)
                        {
                            row.Cmd = Gt2Constants.CmdSetAd;
                            row.Data = effAd;
                        }
                        return;
                    }
                    clone.Id = nextId;
                    clone.Ad = effAd;
                    clone.Sr = newSr;
                    clone.PrimaryLayerVol = 15;
                    clone.BakedFromInstId = dryDef.BakedFromInstId > 0 ? dryDef.BakedFromInstId : dryDef.Id;
                    clone.DualLayerInstId = 0;
                    clone.ExtraLayers = null;
                    clone.AutoVariantRule = null;
                    clone.DrumLayerInstId = 0;
                    clone.IsMelodicClone = !dryDef.IsPercussion;
                    instruments.Add(clone);
                    onCloneCreated?.Invoke(clone);
                    bakedId = clone.Id;
                    drySrBakeCache[key] = bakedId;
                }
                row.Inst = (byte)bakedId;
                if (row.Cmd is Gt2Constants.CmdSetAd or Gt2Constants.CmdSetSr)
                {
                    row.Cmd = Gt2Constants.CmdNone;
                    row.Data = 0;
                }
                return;
            }
        }
        if (row.Cmd is Gt2Constants.CmdSetSr or Gt2Constants.CmdSetAd)
        {
            row.Cmd = Gt2Constants.CmdNone;
            row.Data = 0;
        }
    }

    private static void ClearStaleCmdSetAd(ref TrackerRow row)
    {
        if (row.Cmd == Gt2Constants.CmdSetAd)
        {
            row.Cmd = Gt2Constants.CmdNone;
            row.Data = 0;
        }
    }

    private static void ClearOrphanSubLayerNotes(
        TrackerRow[][] chRows,
        QuantizedEvent?[][]? chActiveEv,
        int totalRows,
        int primaryCh,
        int rStart,
        InstrumentDef origInsDef,
        IReadOnlyList<InstrumentDef> instruments)
    {
        HashSet<int>? orphanSubIds = null;
        if (origInsDef.DrumLayerInstId > 0)
        {
            orphanSubIds ??= [];
            orphanSubIds.Add(origInsDef.DrumLayerInstId);
        }
        if (origInsDef.DualLayerInstId > 0)
        {
            orphanSubIds ??= [];
            orphanSubIds.Add(origInsDef.DualLayerInstId);
        }
        if (origInsDef.ExtraLayers is { Count: > 0 })
        {
            orphanSubIds ??= [];
            foreach (var ex in origInsDef.ExtraLayers)
            {
                if (ex.InstId > 0)
                    orphanSubIds.Add(ex.InstId);
            }
        }
        if (orphanSubIds is not { Count: > 0 })
            return;

        QuantizedEvent? primaryEv = chActiveEv is not null && primaryCh < chActiveEv.Length && rStart < chActiveEv[primaryCh].Length
            ? chActiveEv[primaryCh][rStart]
            : null;
        int primaryChip = DualSid.SidChipOf(primaryCh);

        for (int oc = 0; oc < chRows.Length; oc++)
        {
            if (oc == primaryCh)
                continue;
            int candInstId = chRows[oc][rStart].Inst;
            if (candInstId <= 0)
                continue;
            var candDef = candInstId <= instruments.Count ? instruments[candInstId - 1] : null;
            bool idMatches = orphanSubIds.Contains(candInstId)
                || (candDef is { BakedFromInstId: > 0 } && orphanSubIds.Contains(candDef.BakedFromInstId));
            if (!idMatches)
                continue;

            var secEv = chActiveEv is not null && oc < chActiveEv.Length ? chActiveEv[oc][rStart] : null;
            if (secEv is not null)
            {
                if (!secEv.IsLayerSecondary)
                    continue;
                bool ownedByPrimary = secEv.ParentEvent is not null
                    ? (primaryEv is not null && ReferenceEquals(secEv.ParentEvent, primaryEv))
                    : secEv.PrimaryChannel is int pc
                        ? pc == primaryCh
                        : (primaryEv is null || (secEv.Trk == primaryEv.Trk && secEv.R0 == primaryEv.R0));
                if (!ownedByPrimary)
                    continue;
            }
            else if (chActiveEv is not null)
            {
                // Stage2Percussion writes SL1/SL2 drum companions without populating chActiveEv;
                // allow cleanup only for explicit percussion sub-layer instruments belonging to origInsDef.
                bool isDrumCompanion = origInsDef.IsPercussion
                    && candDef is { IsPercussion: true }
                    && IsSubLayerInstName(candDef.Name);
                if (!isDrumCompanion)
                    continue;
            }
            else
            {
                // Without event ownership metadata, only clear explicit SLx sub-layers on the same chip.
                if (DualSid.SidChipOf(oc) != primaryChip || candDef is null || !IsSubLayerInstName(candDef.Name))
                    continue;
            }

            ClearOrphanSubLayerRow(chRows[oc], rStart, preserveGateOff: true);
            if (chActiveEv is not null && oc < chActiveEv.Length)
                chActiveEv[oc][rStart] = null;
            for (int rr = rStart + 1; rr < totalRows; rr++)
            {
                if (secEv is not null && chActiveEv is not null && oc < chActiveEv.Length && ReferenceEquals(chActiveEv[oc][rr], secEv))
                {
                    ClearOrphanSubLayerRow(chRows[oc], rr);
                    chActiveEv[oc][rr] = null;
                }
                else
                {
                    if (chRows[oc][rr].Note == Gt2Constants.NoteKeyOff && chRows[oc][rr].Inst == 0)
                        ClearOrphanSubLayerRow(chRows[oc], rr);
                    break;
                }
            }
        }
    }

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
        IReadOnlyDictionary<int, HashSet<int>>? globalFiltInstsBySec = null,
        IReadOnlyDictionary<int, DryTwinFallback>? dryTwinFallbacks = null,
        double secPerRow = 0.08,
        int chipIdx = 0,
        Dictionary<(int ChipIdx, int SecId), HashSet<int>>? phraseDryTwinTracksByChip = null)
    {
        var (c0, c1, c2) = chipChTuple ?? (0, 1, 2);
        int[] chipChArr = [c0, c1, c2];
        int[] chipRevTuple = [c2, c1, c0];
        var ftLRef = tables.FtL;
        var ftRRef = tables.FtR;
        int? ftBypassFp = null;
        var drySrBakeCache = new Dictionary<(int DryInstId, byte Ad, byte Sr), int>();
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);

        int GetOrCreateBypassFp()
        {
            if (ftBypassFp is { } cached)
                return cached;
            int bypassLimit = Math.Min(ftLRef.Count - 1, Gt2Constants.MaxTableRows);
            for (int idxB = 0; idxB < bypassLimit; idxB++)
            {
                if (ftLRef[idxB] == Gt2Constants.FilterLp && ftRRef[idxB] == 0x00 &&
                    ftLRef[idxB + 1] == Gt2Constants.TableEndJump && ftRRef[idxB + 1] == 0x00)
                {
                    ftBypassFp = idxB + 1;
                    return ftBypassFp.Value;
                }
            }
            if (ftLRef.Count <= 253)
            {
                ftBypassFp = ftLRef.Count + 1;
                ftLRef.Add(Gt2Constants.FilterLp); ftLRef.Add(Gt2Constants.TableEndJump);
                ftRRef.Add(0x00); ftRRef.Add(0x00);
                return ftBypassFp.Value;
            }
            return 0;
        }

        var ftMaskHoldCache = new Dictionary<(byte Mode, byte Res, byte Mask), int>();
        int GetOrCreateMaskHoldFp(byte mode, byte res, byte mask)
        {
            byte mHeader = (byte)((mode & 0x70) | 0x80);
            byte rByte = (byte)(((res & 0x0F) << 4) | (mask & 0x07));
            var ck = (mHeader, rByte, (byte)(mask & 0x07));
            if (ftMaskHoldCache.TryGetValue(ck, out int cached))
                return cached;
            for (int idxM = 0; idxM < ftLRef.Count - 1; idxM++)
            {
                if (ftLRef[idxM] == mHeader && ftRRef[idxM] == rByte &&
                    ftLRef[idxM + 1] == Gt2Constants.TableEndJump && tables.GetFtJumpTarget(idxM + 2) == 0)
                {
                    ftMaskHoldCache[ck] = idxM + 1;
                    return idxM + 1;
                }
            }
            if (ftLRef.Count <= Gt2Constants.MaxTableRows - 2)
            {
                int fp = ftLRef.Count + 1;
                ftLRef.Add(mHeader);
                ftRRef.Add(rByte);
                tables.AppendFtJump(0);
                ftMaskHoldCache[ck] = fp;
                return fp;
            }
            return 0;
        }

        FtProgInfo? ParseFtProg(int fpPtr) => ParseFtProgFromTables(ftLRef, ftRRef, fpPtr, tables.FtJumpTargets);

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
                    int targetTicks = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(ticks1x * msScale)));
                    if (msScale < 1.0 || absDiff >= targetTicks)
                    {
                        int stepMag = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(absDiff / (double)targetTicks)));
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
            tables.AppendFtJump(jmpDst);
            ftFadeCache[cacheK] = fadeStart;
            return fadeStart;
        }

        var viterbiMaskCloneCache = new Dictionary<(int BaseFp, byte Mask), int>();
        int GetOrCreateMaskedFp(int baseFp, byte targetMask) =>
            FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
                tables, baseFp, targetMask, viterbiMaskCloneCache, Gt2Constants.MaxTableRows);

        bool TryGetFilterHardwareProps(int fpPtr, out byte mode, out int cutoff, out byte res, out bool hasSweep) =>
            Stage3Fx.TryGetFilterHardwareProps(tables, fpPtr, out mode, out cutoff, out res, out hasSweep);

        // Build DryTwin fallback map from explicit caller map + same-GroupId dry sibling instruments.
        var dryMap = new Dictionary<int, DryTwinFallback>();
        if (dryTwinFallbacks is not null)
        {
            foreach (var (filtId, fb) in dryTwinFallbacks)
            {
                if (filtId >= 1 && filtId <= instruments.Count &&
                    fb.DryInstId >= 1 && fb.DryInstId <= instruments.Count &&
                    fb.DryInstId != filtId)
                {
                    dryMap[filtId] = new DryTwinFallback(fb.DryInstId, SanitizeNonNegative(fb.FilterDeprivationCost));
                }
            }
        }
        var (subLayerIds, drumSubLayerIds) = CollectSubLayerSets(instruments);

        if (instruments.Count > 1)
        {
            var byGroup = new Dictionary<int, List<InstrumentDef>>();
            for (int idxIns = 1; idxIns <= instruments.Count; idxIns++)
            {
                var ins = instruments[idxIns - 1];
                if (subLayerIds.Contains(idxIns) ||
                    ins.IsRingmodModulator ||
                    ins.IsPercussionTransient)
                    continue;
                if (ins.AutoVariantRule is { GroupId: > 0 } rule)
                {
                    if (!byGroup.TryGetValue(rule.GroupId, out var gList))
                    {
                        gList = [];
                        byGroup[rule.GroupId] = gList;
                    }
                    gList.Add(ins);
                }
            }

            foreach (var gList in byGroup.Values)
            {
                if (gList.Count < 2)
                    continue;
                var dryCands = gList
                    .Where(d => FilterMaskAndCoherencePrimitives.IsEffectivelyDryInstrument(d.Id, d, origInstFp))
                    .ToList();
                if (dryCands.Count == 0)
                    continue;
                foreach (var fIns in gList)
                {
                    if (dryMap.ContainsKey(fIns.Id))
                        continue;
                    int fFp = fIns.IsPerNoteFilter && fIns.FtPtr > 0 ? fIns.FtPtr : origInstFp.GetValueOrDefault(fIns.Id, 0);
                    if (fFp <= 0)
                        continue;
                    var bestDry = dryCands
                        .OrderBy(d => string.Equals(d.AutoVariantRule?.RegisterPreset, fIns.AutoVariantRule?.RegisterPreset, StringComparison.Ordinal) ? 0 : 1)
                        .ThenBy(d => string.Equals(d.AutoVariantRule?.VelocityPreset, fIns.AutoVariantRule?.VelocityPreset, StringComparison.Ordinal) ? 0 : 1)
                        .ThenBy(d => d.Id)
                        .First();
                    double estDeprivation = 0.50;
                    if (TryGetFilterHardwareProps(fFp, out _, out _, out byte resVal, out bool swp))
                        estDeprivation = 0.40 + 0.08 * resVal + (swp ? 0.25 : 0.0);
                    dryMap[fIns.Id] = new DryTwinFallback(bestDry.Id, estDeprivation);
                }
            }
        }

        // Propagate DryTwin fallbacks to AD/SR, tempo, and mask clones via BakedFromInstId so cloned
        // instruments inherit their base instrument's unfiltered fallback for Viterbi sovereignty.
        if (dryMap.Count > 0)
        {
            for (int idxIns = 1; idxIns <= instruments.Count; idxIns++)
            {
                if (dryMap.ContainsKey(idxIns))
                    continue;
                var ins = instruments[idxIns - 1];
                if (subLayerIds.Contains(idxIns) ||
                    ins.IsRingmodModulator ||
                    ins.IsPercussionTransient ||
                    ins.BakedFromInstId <= 0 ||
                    FilterMaskAndCoherencePrimitives.IsEffectivelyDryInstrument(idxIns, ins, origInstFp))
                    continue;

                var visited = new HashSet<int> { idxIns };
                int curBase = ins.BakedFromInstId;
                while (curBase >= 1 && curBase <= instruments.Count && visited.Add(curBase))
                {
                    if (dryMap.TryGetValue(curBase, out var inheritedFb) && inheritedFb.DryInstId != idxIns)
                    {
                        dryMap[idxIns] = inheritedFb;
                        break;
                    }
                    int nextBase = instruments[curBase - 1].BakedFromInstId;
                    if (nextBase <= 0)
                        break;
                    curBase = nextBase;
                }
            }
        }

        var dryTwinIds = new HashSet<int>();
        foreach (var fbVal in dryMap.Values)
            dryTwinIds.Add(fbVal.DryInstId);

        // Phrase-level Trellis DryTwin enforcement: honor Trellis's per-phrase "Filtered OR Dry" decision
        // deterministically across the entire phrase so no beat-by-beat ping-pong occurs in Viterbi.
        if (phraseDryTwinTracksByChip is { Count: > 0 } && totalRows > 0)
        {
            var origCurInst = new int[3];
            var emittedCurInst = new int[3];
            for (int r = 0; r < totalRows; r++)
            {
                int secIdR = getSecIdFn(r);
                phraseDryTwinTracksByChip.TryGetValue((chipIdx, secIdR), out var dryTrkSet);
                for (int lc = 0; lc < 3; lc++)
                {
                    int ch = chipChArr[lc];
                    var row = chRows[ch][r];
                    bool isNoteOn = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;
                    if (row.Inst > 0)
                    {
                        origCurInst[lc] = row.Inst;
                        emittedCurInst[lc] = row.Inst;
                    }

                    if (!isNoteOn)
                        continue;

                    var ev = chActiveEv[ch][r];
                    bool swapToDry = dryTrkSet is not null && ev is not null && dryTrkSet.Contains(ev.Trk);
                    bool isPortaSlur = row.Inst == 0 && row.Cmd == Gt2Constants.CmdTonePorta;
                    if (swapToDry)
                    {
                        if (isPortaSlur && emittedCurInst[lc] > 0 && dryTwinIds.Contains(emittedCurInst[lc]))
                            continue;
                        int origId = row.Inst > 0 ? row.Inst : origCurInst[lc];
                        if (origId > 0 && dryMap.TryGetValue(origId, out var dryFb))
                        {
                            chRows[ch][r].Inst = (byte)dryFb.DryInstId;
                            emittedCurInst[lc] = dryFb.DryInstId;
                            if (origId >= 1 && origId <= instruments.Count)
                            {
                                var oldDef = instruments[origId - 1];
                                if (dryFb.DryInstId >= 1 && dryFb.DryInstId <= instruments.Count)
                                {
                                    RescaleCmdSetSrForDryTwin(
                                        ref chRows[ch][r],
                                        oldDef,
                                        instruments[dryFb.DryInstId - 1],
                                        instruments,
                                        drySrBakeCache,
                                        onCloneCreated: c => dryTwinIds.Add(c.Id),
                                        evDyn: chActiveEv[ch][r]?.Dyn,
                                        evDurSec: chActiveEv[ch][r] is { } ev741 ? Math.Max(1, ev741.R1 - r) * secPerRow : null);
                                    emittedCurInst[lc] = chRows[ch][r].Inst;
                                }
                                ClearOrphanSubLayerNotes(chRows, chActiveEv, totalRows, ch, r, oldDef, instruments);
                            }
                        }
                    }
                    else if (!isPortaSlur && row.Inst == 0 && origCurInst[lc] > 0 && emittedCurInst[lc] != origCurInst[lc])
                    {
                        // Restore the original filtered instrument if a prior phrase swapped this channel to Dry1v.
                        chRows[ch][r].Inst = (byte)origCurInst[lc];
                        emittedCurInst[lc] = origCurInst[lc];
                    }
                }
            }
        }

        bool IsExplicitlyDryInst(int instId, InstrumentDef ins) =>
            FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(instId, ins, origInstFp, dryTwinIds);

        int StripDryOnlyMaskBits(int fp, bool[] drySeenByLc, bool[] nonDryMelodicByLc)
        {
            if (fp < 1 || fp > ftRRef.Count)
                return fp;
            byte curMask = (byte)(ftRRef[fp - 1] & 0x07);
            byte strippedMask = FilterMaskAndCoherencePrimitives.StripDryOnlyBitsFromMask(
                curMask, drySeenByLc, nonDryMelodicByLc);
            if (strippedMask == curMask)
                return fp;
            return strippedMask == 0 ? 0 : GetOrCreateMaskedFp(fp, strippedMask);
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
            var secScan = new Dictionary<int, (int FpS, int ModeS, int CurResMask, int CurMask, HashSet<int> FiltInsts, HashSet<int>[] UnfiltInstsByLc, bool[] PercByLc)>();
            var chipFiltInstsByMode = new Dictionary<int, HashSet<int>>();

            foreach (var (sId, sRows) in secRowsMap)
            {
                int fpS = effSecFtMap.GetValueOrDefault(sId, 0);
                if (fpS < 1 || fpS > ftLRef.Count || ftLRef[fpS - 1] < 0x80 || ftLRef[fpS - 1] == Gt2Constants.TableEndJump)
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
                var drySeenByLc = new bool[3];
                var nonDryMelodicByLc = new bool[3];

                foreach (int r in sRows)
                {
                    for (int lc = 0; lc < 3; lc++)
                    {
                        int chIdx = chipChArr[lc];
                        byte nb = chRows[chIdx][r].Note;
                        int insId = chRows[chIdx][r].Inst;
                        if (nb < Gt2Constants.NoteMin || nb > Gt2Constants.NoteMax || insId <= 0 || insId > instruments.Count)
                            continue;
                        var insD = instruments[insId - 1];
                        if (insD.IsPercussion)
                        {
                            if (FilterMaskAndCoherencePrimitives.IsEffectivelyDryInstrument(insId, insD, origInstFp))
                            {
                                percByLc[lc] = true;
                                drySeenByLc[lc] = true;
                                continue;
                            }
                            if (drumSubLayerIds.Contains(insId))
                            {
                                // Secondary SL1/SL2 drum companions must not claim equal-footing chip filter ownership
                                // or inherit an uninvited foreign section filter mask.
                                percByLc[lc] = true;
                                drySeenByLc[lc] = true;
                                continue;
                            }
                            // Primary filtered SidFont/autotuned percussion participates on equal footing with melodic filtered voices.
                            nonDryMelodicByLc[lc] = true;
                            if ((curMask & (1 << lc)) != 0)
                                filtInsts.Add(insId);
                            continue;
                        }
                        if (insD.IsRingmodModulator)
                            continue;
                        if (IsExplicitlyDryInst(insId, insD))
                        {
                            drySeenByLc[lc] = true;
                            continue;
                        }
                        nonDryMelodicByLc[lc] = true;
                        int canonId = layerBToParent.GetValueOrDefault(insId, insId);
                        if ((curMask & (1 << lc)) != 0)
                            filtInsts.Add(canonId);
                        else
                            unfiltInstsByLc[lc].Add(canonId);
                    }
                }

                // Strip explicitly dry (Dry1v / DryTwin) voices from chip-wide $D417 section masks
                // when they do not share the voice with any non-dry melodic instrument in this section.
                int strippedFpS = StripDryOnlyMaskBits(fpS, drySeenByLc, nonDryMelodicByLc);
                if (strippedFpS == 0)
                {
                    effSecFtMap[sId] = 0;
                    continue;
                }
                if (strippedFpS != fpS)
                {
                    effSecFtMap[sId] = strippedFpS;
                    fpS = strippedFpS;
                    curResMask = ftRRef[fpS - 1] & 0xFF;
                    curMask = curResMask & 0x07;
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
                    int newFp = GetOrCreateMaskedFp(item.FpS, (byte)(item.CurMask | addBits));
                    if (newFp != item.FpS)
                        effSecFtMap[sId] = newFp;
                }
            }
        }

        bool StartsPerNoteFilter(int chIdx, int rowIdx)
        {
            var row = chRows[chIdx][rowIdx];
            int insId = row.Inst;
            return row.Note >= Gt2Constants.NoteMin && row.Note <= Gt2Constants.NoteMax &&
                   row.Cmd != Gt2Constants.CmdTonePorta &&
                   insId >= 1 && insId <= instruments.Count &&
                   instruments[insId - 1].IsPerNoteFilter;
        }

        bool viterbiApplied = false;
        var secFpByRow = new int[totalRows];
        var secTransRows = new HashSet<int>();
        bool hasAnyFp = false;
        var breathRows = new List<int>();

        void ApplyFilterBreathing()
        {
            if (!hasAnyFp || totalRows < 16 || ftLRef.Count >= 245)
                return;

            bool is6581F = DualSid.Is6581(sidModel);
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
                        !ev.IsReverbEcho &&
                        !ev.IsRingmodMod &&
                        !ev.IsDrum)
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
                if (infoB is null || infoB.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                    return 0;
                int loopDst;
                if (baseFp < ftLRef.Count && ftLRef[baseFp] == 0x00)
                    loopDst = (baseFp + 1 < ftLRef.Count && ftLRef[baseFp + 1] != Gt2Constants.TableEndJump) ? (baseFp + 2) : 0;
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
                    int ticksR = Math.Max(1, MusicMath.RoundToInt(ticks1x * msScale));
                    int stepMag = Math.Max(1, Math.Min(127, absDiff / ticksR));
                    byte deltaB = (byte)((diffC > 0 ? stepMag : (256 - stepMag)) & 0xFF);
                    sweepRows.Add(((byte)(ticksR & 0xFF), deltaB));
                    reachedC = fromC + (diffC > 0 ? ticksR * stepMag : -ticksR * stepMag);
                }
                else
                {
                    int targetTicks = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(0.080 * GmPrograms.PalFps * msScale)));
                    double durStep1Ms = absDiff * (1000.0 / (GmPrograms.PalFps * msScale));
                    if (absDiff >= targetTicks)
                    {
                        int stepMag = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(absDiff / (double)targetTicks)));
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
                        int goalTicks = Math.Max(absDiff, Math.Min(127, MusicMath.RoundToInt(0.060 * GmPrograms.PalFps * msScale)));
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
                tables.AppendFtJump(loopDst);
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
                if (infoCur is null || infoCur.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                {
                    prevBBase = baseFp;
                    curBC = -1;
                    continue;
                }
                int baseC = infoCur.Cutoff;
                if (baseFp != prevBBase || curBC < 0)
                {
                    if (baseFp != prevBBase && prevBBase > 0 && curBC >= 0 && secTransRows.Contains(r))
                    {
                        var prevInfoTr = ParseFtProg(prevBBase);
                        if (prevInfoTr is not null && curBC != prevInfoTr.SteadyCutoff)
                        {
                            int liveFadeFp = GetOrBuildFadeFp(prevBBase, baseFp, curBC);
                            if (liveFadeFp > 0 && liveFadeFp <= Gt2Constants.MaxTableRows)
                            {
                                foreach (int cTr in chipChArr)
                                {
                                    if (chRows[cTr][r].Cmd == Gt2Constants.CmdSetFilterPtr)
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
                int baseRes = (infoCur.ResMask >> 4) & 0x0F;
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
                    localStep = Math.Max(1, Math.Min(stepSzF, MusicMath.RoundToInt(baseC * (baseRes >= 4 ? 0.06 : 0.10))));
                    effMinC = Math.Min(baseC, Math.Max(minCF, MusicMath.RoundToInt(baseC * 0.85)));
                }
                int effMaxC = Math.Max(maxCF, baseC);
                int targetC = Math.Max(effMinC, Math.Min(effMaxC, baseC + wantStep * localStep));
                if (targetC == curBC)
                    continue;

                int targetFp = GetBreathFp(baseFp, curBC, targetC);
                if (targetFp <= 0)
                    continue;

                var chOrder = chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= Gt2Constants.NoteMin && chRows[ck][r].Note <= Gt2Constants.NoteMax) ? 1 : 0);
                foreach (int cFp in chOrder)
                {
                    if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                    {
                        chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                        chRows[cFp][r].Data = (byte)targetFp;
                        curBC = targetC;
                        lastBR = r;
                        breathRows.Add(r);
                        break;
                    }
                }
            }
        }

        if (dryMap.Count > 0 && totalRows > 0)
        {
            // Scan per-row voice state on this SID chip and split into change-point segments.
            var rowInst = new int[totalRows, 3];
            var rowActive = new bool[totalRows, 3];
            var rowNoteOn = new bool[totalRows, 3];
            var rowLegato = new bool[totalRows, 3];
            var boundaries = new List<int> { 0 };

            var curActive = new bool[3];
            var curInst = new int[3];
            var hadEv = new bool[3];

            for (int r = 0; r < totalRows; r++)
            {
                bool isBoundary = r > 0 && effSecFtMap is not null && getSecIdFn(r) != getSecIdFn(r - 1);
                for (int lc = 0; lc < 3; lc++)
                {
                    int ch = chipChArr[lc];
                    var row = chRows[ch][r];
                    var ev = chActiveEv[ch][r];
                    if (ev is not null)
                        hadEv[lc] = true;

                    bool isNoteOn = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax;
                    bool isKeyOff = row.Note == Gt2Constants.NoteKeyOff;
                    bool isKeyOn = row.Note == Gt2Constants.NoteKeyOn;
                    bool wasActive = curActive[lc];
                    bool legato = false;

                    if (isNoteOn)
                    {
                        if (row.Inst > 0)
                            curInst[lc] = row.Inst;
                        else
                            legato = wasActive;
                        curActive[lc] = curInst[lc] > 0;
                        isBoundary = true;
                    }
                    else if (isKeyOff)
                    {
                        if (wasActive)
                            isBoundary = true;
                        curActive[lc] = false;
                        curInst[lc] = 0;
                        hadEv[lc] = false;
                    }
                    else if (isKeyOn)
                    {
                        if (!wasActive)
                            isBoundary = true;
                        curActive[lc] = curInst[lc] > 0;
                    }
                    else if (hadEv[lc] && ev is null && wasActive)
                    {
                        curActive[lc] = false;
                        curInst[lc] = 0;
                        hadEv[lc] = false;
                        isBoundary = true;
                    }

                    rowInst[r, lc] = curInst[lc];
                    rowActive[r, lc] = curActive[lc];
                    rowNoteOn[r, lc] = isNoteOn;
                    rowLegato[r, lc] = legato;
                }
                if (isBoundary && r > 0)
                    boundaries.Add(r);
            }
            boundaries.Add(totalRows);

            int segCount = boundaries.Count - 1;
            var viterbiSegs = new List<(FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2)>(segCount);
            var segOrigFp = new int[segCount, 3];
            var segOrigInst = new int[segCount, 3];
            var segIsNoteOn = new bool[segCount, 3];

            bool hasDryCandidateOnChip = false;
            bool hasContention = false;
            var vs = new FilterVoiceSegment[3];

            for (int t = 0; t < segCount; t++)
            {
                int rStart = boundaries[t];
                int rEnd = boundaries[t + 1];
                double durRows = Math.Max(1, rEnd - rStart);
                int secFp = effSecFtMap is not null ? effSecFtMap.GetValueOrDefault(getSecIdFn(rStart), 0) : 0;
                int secMask = (secFp >= 1 && secFp <= ftRRef.Count && ftLRef[secFp - 1] >= 0x80 && ftLRef[secFp - 1] != Gt2Constants.TableEndJump)
                    ? (ftRRef[secFp - 1] & 0x07)
                    : 0;

                for (int lc = 0; lc < 3; lc++)
                {
                    int instId = rowInst[rStart, lc];
                    bool active = rowActive[rStart, lc] && instId >= 1 && instId <= instruments.Count;
                    bool noteOn = rowNoteOn[rStart, lc];
                    bool legato = rowLegato[rStart, lc];
                    segOrigInst[t, lc] = instId;
                    segIsNoteOn[t, lc] = noteOn;

                    if (!active)
                    {
                        vs[lc] = default;
                        continue;
                    }

                    var ins = instruments[instId - 1];
                    var activeEv = chActiveEv[chipChArr[lc]][rStart];
                    bool phraseLockedFiltered = false;
                    if (phraseDryTwinTracksByChip is { Count: > 0 } && activeEv is not null &&
                        phraseDryTwinTracksByChip.TryGetValue((chipIdx, getSecIdFn(rStart)), out var phrDrySet))
                    {
                        phraseLockedFiltered = !phrDrySet.Contains(activeEv.Trk);
                    }
                    bool hasDryTwin = dryMap.TryGetValue(instId, out var fb);
                    bool isDryCand = !phraseLockedFiltered && hasDryTwin;
                    int fp = (ins.IsPerNoteFilter && ins.FtPtr > 0)
                        ? ins.FtPtr
                        : origInstFp.GetValueOrDefault(instId, 0);
                    bool isDrumSubCompanion = ins.IsPercussion && drumSubLayerIds.Contains(instId);
                    bool isPercDry = ins.IsPercussion && fp == 0;
                    bool excluded = !hasDryTwin && (isPercDry || isDrumSubCompanion || ins.IsRingmodModulator || ins.IsChord);
                    bool isExplicitlyDry = !hasDryTwin && fp == 0 && IsExplicitlyDryInst(instId, ins);
                    if (fp == 0 && !excluded && !isExplicitlyDry && secFp > 0 && (secMask & (1 << lc)) != 0)
                        fp = secFp;

                    bool needsFilt = !excluded && fp > 0;
                    if (!needsFilt)
                    {
                        vs[lc] = new FilterVoiceSegment(
                            IsActive: true,
                            IsNoteOn: noteOn,
                            NeedsFilter: false,
                            HasActiveSweep: false,
                            FilterDeprivationCost: 0.0,
                            DurationTicks: durRows,
                            GateHeld: t > 0 && rowActive[boundaries[t - 1], lc] && (!noteOn || legato));
                        continue;
                    }

                    if (isDryCand)
                        hasDryCandidateOnChip = true;

                    segOrigFp[t, lc] = fp;
                    TryGetFilterHardwareProps(fp, out byte mode, out int cutoff, out byte res, out bool hasSweep);
                    double prioScale = activeEv is not null
                        ? 0.55 + 0.08 * Math.Clamp(activeEv.Prio, 0, 14)
                        : 1.0;
                    double baseDep;
                    if (hasDryTwin)
                    {
                        // Measured SidFont deprivation cost (dryLoss - filtLoss) — do not double-scale.
                        baseDep = fb.FilterDeprivationCost;
                    }
                    else
                    {
                        bool hasNoise = FilterMaskAndCoherencePrimitives.HasNoiseWaveform(tables, ins.WtPtr);
                        bool chipIs6581 = DualSid.Is6581(sidModel);
                        double filtSens = FilterMaskAndCoherencePrimitives.ComputeLayerFilterSensitivity(
                            hasNoise, mode, cutoff, res, chipIs6581);
                        baseDep = 0.45 * filtSens + (hasSweep ? 0.20 : 0.0);
                    }
                    double dep = baseDep * prioScale;
                    bool prevActive = t > 0 && rowActive[boundaries[t - 1], lc];
                    bool gateHeld = prevActive && (!noteOn || legato);
                    bool isPercVoice = ins.IsPercussion || activeEv?.IsDrum == true;
                    if (isPercVoice)
                    {
                        bool contestedByMelodic = false;
                        for (int olc = 0; olc < 3; olc++)
                        {
                            if (olc == lc || !rowActive[rStart, olc])
                                continue;
                            int oId = rowInst[rStart, olc];
                            if (oId < 1 || oId > instruments.Count)
                                continue;
                            var oIns = instruments[oId - 1];
                            var oEv = chActiveEv[chipChArr[olc]][rStart];
                            if (!oIns.IsPercussion && oEv?.IsDrum != true)
                            {
                                contestedByMelodic = true;
                                break;
                            }
                        }
                        if (contestedByMelodic)
                            dep *= 0.45;
                    }
                    else if (gateHeld)
                    {
                        dep *= 1.15;
                    }

                    vs[lc] = new FilterVoiceSegment(
                        IsActive: true,
                        IsNoteOn: noteOn,
                        NeedsFilter: true,
                        HasActiveSweep: hasSweep,
                        FilterDeprivationCost: dep,
                        DurationTicks: durRows,
                        FilterMode: mode,
                        FilterCutoff: cutoff,
                        GateHeld: gateHeld,
                        FilterRes: res);
                }

                // Check multi-voice filter contention on this segment
                int needCnt = (vs[0].NeedsFilter ? 1 : 0) + (vs[1].NeedsFilter ? 1 : 0) + (vs[2].NeedsFilter ? 1 : 0);
                if (needCnt >= 2)
                {
                    for (int a = 0; a < 3 && !hasContention; a++)
                    {
                        if (!vs[a].NeedsFilter) continue;
                        for (int b = a + 1; b < 3; b++)
                        {
                            if (!vs[b].NeedsFilter) continue;
                            if (!FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                    vs[a].FilterMode, vs[a].FilterCutoff, vs[a].FilterRes, vs[a].HasActiveSweep,
                                    vs[b].FilterMode, vs[b].FilterCutoff, vs[b].FilterRes, vs[b].HasActiveSweep,
                                    maxCutoffOctaves: 0.35, maxResDelta: 3,
                                    is6581: DualSid.Is6581(sidModel)))
                            {
                                hasContention = true;
                                break;
                            }
                        }
                    }
                }

                bool chipIs6581Seg = DualSid.Is6581(sidModel);
                if (!hasContention && t > 0)
                {
                    var prevTup = viterbiSegs[t - 1];
                    for (int a = 0; a < 3 && !hasContention; a++)
                    {
                        var pa = GetVoice(in prevTup, a);
                        if (!pa.NeedsFilter) continue;
                        for (int b = 0; b < 3; b++)
                        {
                            if (!vs[b].NeedsFilter) continue;
                            // Identical solo sweep continuing on the same voice is not a contention event.
                            if (a == b && pa.HasActiveSweep && vs[b].HasActiveSweep
                                && pa.FilterMode == vs[b].FilterMode
                                && pa.FilterCutoff == vs[b].FilterCutoff
                                && pa.FilterRes == vs[b].FilterRes)
                            {
                                continue;
                            }
                            if (!FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                    pa.FilterMode, pa.FilterCutoff, pa.FilterRes, pa.HasActiveSweep,
                                    vs[b].FilterMode, vs[b].FilterCutoff, vs[b].FilterRes, vs[b].HasActiveSweep,
                                    maxCutoffOctaves: 0.35, maxResDelta: 3,
                                    is6581: chipIs6581Seg))
                            {
                                hasContention = true;
                                break;
                            }
                        }
                    }
                }

                viterbiSegs.Add((vs[0], vs[1], vs[2]));
            }

            if (hasDryCandidateOnChip && (dryTwinFallbacks is not null || hasContention))
            {
                // Continuous gap-proportional owner hold bonus + dry-flip seam penalty reduces rapid
                // filtered<->dry ping-pong inside continuous phrases while allowing clean section transitions.
                var decisions = SolveFilterTimelineViterbi(
                    viterbiSegs,
                    shortGapHoldBonus: 0.14,
                    dryFlipPenalty: 0.35,
                    is6581: DualSid.Is6581(sidModel));
                viterbiApplied = true;

                // Enforce section-level "Filtered OR Dry" consistency per (secId, track, instFamily) when no
                // caller-supplied phraseDryTwinTracksByChip lock already decided that section:
                // prevent Viterbi from flipping isolated notes (e.g. 1 note on a sibling voice)
                // to a DryTwin inside a predominantly filtered phrase or vice versa, while never
                // conflating distinct instruments that share the same track (e.g. lead vs. bass).
                int ResolveLockFamilyId(int instId)
                {
                    int curId = instId;
                    Span<int> visited = stackalloc int[17];
                    int visCount = 0;
                    for (int hop = 0; hop < 16 && curId >= 1 && curId <= instruments.Count; hop++)
                    {
                        bool seen = false;
                        for (int vi = 0; vi < visCount; vi++)
                        {
                            if (visited[vi] == curId) { seen = true; break; }
                        }
                        if (seen) break;
                        if (visCount < visited.Length) visited[visCount++] = curId;
                        int parent = instruments[curId - 1].BakedFromInstId;
                        if (parent <= 0 || parent == curId) break;
                        curId = parent;
                    }
                    return curId;
                }
                var autoSecDryLocks = new Dictionary<(int SecId, int Trk, int FamId), bool>();
                {
                    var filtDurBySecTrk = new Dictionary<(int SecId, int Trk, int FamId), double>();
                    var dryDurBySecTrk = new Dictionary<(int SecId, int Trk, int FamId), double>();
                    var repFilterBySecTrk = new Dictionary<(int SecId, int Trk, int FamId), (byte Mode, int Cutoff)>();
                    var overlappingPairs = new HashSet<((int SecId, int Trk, int FamId) A, (int SecId, int Trk, int FamId) B)>();
                    for (int t = 0; t < segCount; t++)
                    {
                        int rStartVote = boundaries[t];
                        int secVote = getSecIdFn(rStartVote);
                        if (phraseDryTwinTracksByChip is { Count: > 0 } &&
                            phraseDryTwinTracksByChip.ContainsKey((chipIdx, secVote)))
                        {
                            continue;
                        }
                        double segDurVote = Math.Max(1, boundaries[t + 1] - rStartVote);
                        var decVote = decisions[t];
                        var activeKeys = new (int SecId, int Trk, int FamId)?[3];
                        for (int lc = 0; lc < 3; lc++)
                        {
                            if (!rowActive[rStartVote, lc])
                                continue;
                            int origIdAny = chRows[chipChArr[lc]][rStartVote].Inst > 0
                                ? chRows[chipChArr[lc]][rStartVote].Inst
                                : segOrigInst[t, lc];
                            var evAny = chActiveEv[chipChArr[lc]][rStartVote];
                            if (origIdAny > 0 && evAny is not null && dryMap.ContainsKey(origIdAny))
                            {
                                var kAny = (secVote, evAny.Trk, ResolveLockFamilyId(origIdAny));
                                activeKeys[lc] = kAny;
                                if (!repFilterBySecTrk.ContainsKey(kAny) && segOrigFp[t, lc] > 0 &&
                                    TryGetFilterHardwareProps(segOrigFp[t, lc], out byte repMode, out int repCut, out _, out _))
                                {
                                    repFilterBySecTrk[kAny] = (repMode, repCut);
                                }
                            }
                            if (!segIsNoteOn[t, lc])
                                continue;
                            int origIdVote = origIdAny;
                            if (origIdVote <= 0 || !dryMap.ContainsKey(origIdVote))
                                continue;
                            var evVote = evAny;
                            if (evVote is null)
                                continue;
                            // Measure actual sounding duration on this chip voice (stopping at key-off/retrigger).
                            double noteDurVote = segDurVote;
                            int endBound = Math.Min(totalRows, evVote.R1);
                            for (int tk = t + 1; tk < segCount && boundaries[tk] < endBound; tk++)
                            {
                                if (!rowActive[boundaries[tk], lc] || segIsNoteOn[tk, lc])
                                    break;
                                noteDurVote += Math.Max(1, Math.Min(boundaries[tk + 1], endBound) - boundaries[tk]);
                            }
                            var keyVote = (secVote, evVote.Trk, ResolveLockFamilyId(origIdVote));
                            if (decVote.ShouldUseDryTwin(lc))
                                dryDurBySecTrk[keyVote] = dryDurBySecTrk.GetValueOrDefault(keyVote) + noteDurVote;
                            else
                                filtDurBySecTrk[keyVote] = filtDurBySecTrk.GetValueOrDefault(keyVote) + noteDurVote;
                        }
                        for (int a = 0; a < 3; a++)
                        {
                            if (activeKeys[a] is not { } ka) continue;
                            for (int b = a + 1; b < 3; b++)
                            {
                                if (activeKeys[b] is not { } kb || ka.Equals(kb)) continue;
                                overlappingPairs.Add(Comparer<(int, int, int)>.Default.Compare(ka, kb) <= 0 ? (ka, kb) : (kb, ka));
                            }
                        }
                    }
                    foreach (var kv in dryDurBySecTrk)
                    {
                        double fDur = filtDurBySecTrk.GetValueOrDefault(kv.Key);
                        // Only lock the section when one mode holds a strict majority; exact ties preserve Viterbi's per-segment resolution.
                        if (fDur > 0.0 && Math.Abs(kv.Value - fDur) > 1e-6)
                            autoSecDryLocks[kv.Key] = kv.Value > fDur;
                    }
                    foreach (var (keyA, keyB) in overlappingPairs)
                    {
                        if (!autoSecDryLocks.TryGetValue(keyA, out bool dryA) || dryA) continue;
                        if (!autoSecDryLocks.TryGetValue(keyB, out bool dryB) || dryB) continue;
                        if (!repFilterBySecTrk.TryGetValue(keyA, out var specA) || !repFilterBySecTrk.TryGetValue(keyB, out var specB))
                            continue;
                        if (specA.Mode != specB.Mode || Math.Abs(specA.Cutoff - specB.Cutoff) > 24)
                        {
                            double durA = filtDurBySecTrk.GetValueOrDefault(keyA);
                            double durB = filtDurBySecTrk.GetValueOrDefault(keyB);
                            autoSecDryLocks.Remove(durA >= durB ? keyB : keyA);
                        }
                    }
                }
                int prevPlacedFp = 0;
                var activeDrySub = new int[3];
                var voiceLockedFiltered = new bool[3];
                ReadOnlySpan<double> sidReleaseSec = SidRelSecTable;
                double effSecPerRow = secPerRow > 1e-4 ? secPerRow : 0.08;
                var filteredReleaseUntilRow = new int[3];
                var prevRowWasFilteredActive = new bool[3];
                var lastFilteredInstR = new int[3];

                for (int t = 0; t < segCount; t++)
                {
                    int rStart = boundaries[t];
                    int rEnd = boundaries[t + 1];
                    var dec = decisions[t];

                    // Update audible filtered release-tail windows per local voice before applying bypass logic.
                    for (int lc = 0; lc < 3; lc++)
                    {
                        if (segIsNoteOn[t, lc])
                            filteredReleaseUntilRow[lc] = 0;
                        if (prevRowWasFilteredActive[lc] && !rowActive[rStart, lc])
                        {
                            int rNib = Math.Clamp(lastFilteredInstR[lc], 0, 15);
                            int relRows = Math.Clamp((int)Math.Ceiling(sidReleaseSec[rNib] / effSecPerRow), 1, Math.Max(1, totalRows));
                            filteredReleaseUntilRow[lc] = Math.Max(filteredReleaseUntilRow[lc], rStart + relRows);
                        }
                    }

                    // Apply DryTwin note-on instrument substitutions and track active DryTwin across legato (Inst == 0) rows.
                    for (int lc = 0; lc < 3; lc++)
                    {
                        int ch = chipChArr[lc];
                        if (!rowActive[rStart, lc])
                        {
                            activeDrySub[lc] = 0;
                            voiceLockedFiltered[lc] = false;
                            continue;
                        }

                        int rowInstAtStart = chRows[ch][rStart].Inst;
                        if (rowInstAtStart > 0)
                            activeDrySub[lc] = 0;

                        if (!segIsNoteOn[t, lc])
                            continue;

                        bool isPortaSlur = rowInstAtStart == 0 && chRows[ch][rStart].Cmd == Gt2Constants.CmdTonePorta;
                        var evAtStart = chActiveEv[ch][rStart];
                        int origIdForLock = rowInstAtStart > 0 ? rowInstAtStart : segOrigInst[t, lc];
                        bool isPhraseLockedFiltered = false;
                        bool hasAutoSecLock = false;
                        bool viterbiWantsDry = dec.ShouldUseDryTwin(lc);
                        if (evAtStart is not null)
                        {
                            int secAtStart = getSecIdFn(rStart);
                            if (phraseDryTwinTracksByChip is { Count: > 0 } &&
                                phraseDryTwinTracksByChip.TryGetValue((chipIdx, secAtStart), out var phrDrySetSub))
                            {
                                if (!phrDrySetSub.Contains(evAtStart.Trk))
                                {
                                    isPhraseLockedFiltered = true;
                                    viterbiWantsDry = false;
                                }
                            }
                            else if (origIdForLock > 0 && dryMap.ContainsKey(origIdForLock) &&
                                autoSecDryLocks.TryGetValue((secAtStart, evAtStart.Trk, ResolveLockFamilyId(origIdForLock)), out bool secLockDry))
                            {
                                hasAutoSecLock = true;
                                viterbiWantsDry = secLockDry;
                            }
                        }
                        if (!viterbiWantsDry)
                        {
                            if (isPortaSlur && activeDrySub[lc] > 0)
                            {
                                voiceLockedFiltered[lc] = false;
                                continue;
                            }
                            voiceLockedFiltered[lc] = isPhraseLockedFiltered || hasAutoSecLock;
                            if (rowInstAtStart == 0 && activeDrySub[lc] > 0 && segOrigInst[t, lc] > 0)
                            {
                                chRows[ch][rStart].Inst = (byte)segOrigInst[t, lc];
                                activeDrySub[lc] = 0;
                            }
                            continue;
                        }
                        voiceLockedFiltered[lc] = false;
                        if (isPortaSlur)
                            continue;

                        int origId = rowInstAtStart > 0 ? rowInstAtStart : segOrigInst[t, lc];
                        if (origId > 0 && dryMap.TryGetValue(origId, out var fb))
                        {
                            if (rowInstAtStart > 0 || activeDrySub[lc] != fb.DryInstId)
                                chRows[ch][rStart].Inst = (byte)fb.DryInstId;
                            activeDrySub[lc] = fb.DryInstId;

                            if (origId >= 1 && origId <= instruments.Count)
                            {
                                var oldDef = instruments[origId - 1];
                                if (fb.DryInstId >= 1 && fb.DryInstId <= instruments.Count)
                                {
                                    RescaleCmdSetSrForDryTwin(
                                        ref chRows[ch][rStart],
                                        oldDef,
                                        instruments[fb.DryInstId - 1],
                                        instruments,
                                        drySrBakeCache,
                                        onCloneCreated: c => dryTwinIds.Add(c.Id),
                                        evDyn: chActiveEv[ch][rStart]?.Dyn,
                                        evDurSec: chActiveEv[ch][rStart] is { } ev1511 ? Math.Max(1, ev1511.R1 - rStart) * secPerRow : null);
                                    if (chRows[ch][rStart].Inst > 0)
                                        activeDrySub[lc] = chRows[ch][rStart].Inst;
                                }
                                // Clean up orphaned SL1/SL2 secondary-layer notes already placed by Stage3Fx.ApplyDualVoiceLayering
                                // whenever Viterbi replaces a multi-voice filtered primary with its 1V DryTwin.
                                ClearOrphanSubLayerNotes(chRows, chActiveEv, totalRows, ch, rStart, oldDef, instruments);
                            }
                        }
                    }

                    // Legato (Inst == 0) continuation after a DryTwin substitution continues playing DryInstId in GT2,
                    // so treat it as dry (do not route it through the hardware filter).
                    int effOwner = dec.OwnerVoice;
                    byte effMask = dec.FilterRoutingMask;
                    for (int lc = 0; lc < 3; lc++)
                    {
                        if (activeDrySub[lc] > 0)
                        {
                            effMask &= (byte)~(1 << lc);
                            if (effOwner == lc)
                                effOwner = -1;
                        }
                    }
                    if (effOwner < 0 && effMask != 0)
                    {
                        for (int lc = 0; lc < 3; lc++)
                        {
                            if ((effMask & (1 << lc)) != 0 && segOrigFp[t, lc] > 0)
                            {
                                effOwner = lc;
                                break;
                            }
                        }
                    }
                    bool lockIs6581 = DualSid.Is6581(sidModel);
                    for (int lc = 0; lc < 3; lc++)
                    {
                        if (activeDrySub[lc] > 0 || !rowActive[rStart, lc] || !voiceLockedFiltered[lc] || segOrigFp[t, lc] <= 0)
                            continue;
                        int bit = 1 << lc;
                        if ((effMask & bit) != 0)
                            continue;
                        if (effOwner < 0)
                        {
                            effOwner = lc;
                            effMask |= (byte)bit;
                        }
                        else if (segOrigFp[t, effOwner] > 0
                            && TryGetFilterHardwareProps(segOrigFp[t, effOwner], out byte owMode, out int owCut, out byte owRes, out bool owSweep)
                            && TryGetFilterHardwareProps(segOrigFp[t, lc], out byte lcMode, out int lcCut, out byte lcRes, out bool lcSweep)
                            && FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                owMode, owCut, owRes, owSweep,
                                lcMode, lcCut, lcRes, lcSweep,
                                maxCutoffOctaves: 0.35, maxResDelta: 3,
                                is6581: lockIs6581))
                        {
                            effMask |= (byte)bit;
                        }
                    }

                    int targetFp = 0;
                    if (effOwner >= 0)
                    {
                        int origFp = segOrigFp[t, effOwner];
                        if (origFp > 0)
                        {
                            // Keep the filter routing bit set for inactive voices still ringing in a
                            // compatible filtered release tail (or static LP->LP widening within
                            // matching resonance delta using exact chip Hz) so $D417 never snaps a
                            // muffled tail straight to unfiltered 20 kHz bypass or into a resonant/diving sweep.
                            bool prevIs6581 = DualSid.Is6581(sidModel);
                            if (prevPlacedFp > 0 && effMask != 0 && effMask != 0x07
                                && TryGetFilterHardwareProps(prevPlacedFp, out byte prevMode, out int prevCut, out byte prevRes, out bool prevSweep)
                                && TryGetFilterHardwareProps(origFp, out byte newMode, out int newCut, out byte newRes, out bool newSweep)
                                && (FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                        prevMode, prevCut, prevRes, prevSweep,
                                        newMode, newCut, newRes, newSweep,
                                        maxCutoffOctaves: 0.35, maxResDelta: 3,
                                        is6581: prevIs6581)
                                    || (!prevSweep && !newSweep
                                        && (prevMode & 0x70) == 0x10 && (newMode & 0x70) == 0x10
                                        && prevCut >= 0 && newCut >= 0
                                        && Math.Abs(newRes - prevRes) <= 3
                                        && FilterMaskAndCoherencePrimitives.CutoffByteToHzExact((byte)Math.Clamp(newCut, 0, 255), prevIs6581)
                                            >= FilterMaskAndCoherencePrimitives.CutoffByteToHzExact((byte)Math.Clamp(prevCut, 0, 255), prevIs6581))))
                            {
                                var prevInfoRel = ParseFtProg(prevPlacedFp);
                                int prevMaskRel = prevInfoRel is not null ? (prevInfoRel.ResMask & 0x07) : 0;
                                for (int lc = 0; lc < 3; lc++)
                                {
                                    int bit = 1 << lc;
                                    if ((prevMaskRel & bit) != 0 && !rowActive[rStart, lc] && rStart < filteredReleaseUntilRow[lc])
                                        effMask |= (byte)bit;
                                }
                            }
                            targetFp = GetOrCreateMaskedFp(origFp, effMask);
                        }
                    }

                    if (targetFp > 0)
                    {
                        bool ownerStartsSameExactFp = false;
                        if (effOwner >= 0 && segIsNoteOn[t, effOwner])
                        {
                            int ownerCh = chipChArr[effOwner];
                            int curOwnerInst = chRows[ownerCh][rStart].Inst;
                            if (curOwnerInst >= 1 && curOwnerInst <= instruments.Count &&
                                instruments[curOwnerInst - 1].IsPerNoteFilter &&
                                instruments[curOwnerInst - 1].FtPtr == targetFp)
                            {
                                ownerStartsSameExactFp = true;
                            }
                        }

                        int ownerIdx = effOwner >= 0 ? effOwner : 0;
                        bool ownerPerNote = effOwner >= 0 && StartsPerNoteFilter(chipChArr[ownerIdx], rStart);
                        bool nonOwnerPerNoteConflict = false;
                        int maxTriggerLc = ownerPerNote ? ownerIdx : -1;
                        int maxTriggerFp = 0;
                        for (int lcChk = 0; lcChk < 3; lcChk++)
                        {
                            if (lcChk == effOwner)
                                continue;
                            var rowChk = chRows[chipChArr[lcChk]][rStart];
                            if (rowChk.Note < Gt2Constants.NoteMin || rowChk.Note > Gt2Constants.NoteMax || rowChk.Cmd == Gt2Constants.CmdTonePorta)
                                continue;
                            int insChk = rowChk.Inst > 0
                                ? rowChk.Inst
                                : (activeDrySub[lcChk] > 0 ? activeDrySub[lcChk] : rowInst[rStart, lcChk]);
                            int fpChk = (insChk >= 1 && insChk <= instruments.Count) ? instruments[insChk - 1].FtPtr : 0;
                            if (fpChk > 0 && fpChk != targetFp)
                            {
                                nonOwnerPerNoteConflict = true;
                                if (lcChk >= maxTriggerLc)
                                {
                                    maxTriggerLc = lcChk;
                                    maxTriggerFp = fpChk;
                                }
                            }
                        }

                        bool placed = false;
                        int ownerLoadedFp = 0;
                        if (effOwner >= 0 && segIsNoteOn[t, effOwner])
                        {
                            int ownerCh = chipChArr[effOwner];
                            int curOwnerInst = chRows[ownerCh][rStart].Inst;
                            if (curOwnerInst >= 1 && curOwnerInst <= instruments.Count &&
                                instruments[curOwnerInst - 1].IsPerNoteFilter &&
                                instruments[curOwnerInst - 1].FtPtr > 0)
                            {
                                ownerLoadedFp = instruments[curOwnerInst - 1].FtPtr;
                            }
                        }

                        bool needsConflictOverride = nonOwnerPerNoteConflict && !(ownerStartsSameExactFp && maxTriggerLc <= ownerIdx);
                        if ((!ownerStartsSameExactFp && (targetFp != prevPlacedFp || t == 0 || ownerPerNote)) || needsConflictOverride)
                        {
                            int placedFp = targetFp;
                            if (!ownerPerNote && prevPlacedFp > 0 && targetFp != prevPlacedFp)
                            {
                                var prevInfoChk = ParseFtProg(prevPlacedFp);
                                var tgtInfoChk = ParseFtProg(targetFp);
                                // Only crossfade when transitioning between distinct filter cutoffs/modes;
                                // never fire a fade when merely narrowing the routing mask of the same filter.
                                bool sameCutoffAndMode = prevInfoChk is not null && tgtInfoChk is not null
                                    && prevInfoChk.Mode == tgtInfoChk.Mode
                                    && prevInfoChk.Cutoff == tgtInfoChk.Cutoff;
                                if (!sameCutoffAndMode)
                                {
                                    int fadeFp = GetOrBuildFadeFp(prevPlacedFp, targetFp);
                                    if (fadeFp > 0)
                                        placedFp = fadeFp;
                                }
                            }

                            // Prefer channels executing at or after every conflicting FtPtr note-on
                            // in GT2 c0->c1->c2 tick order (a 0x0A on the conflicting channel overrides
                            // its own tick-0 FtPtr) so a non-owner voice cannot silently overwrite $D415-$D418.
                            if (placedFp > 0 && placedFp <= Gt2Constants.MaxTableRows)
                            {
                                foreach (int cFp in chipRevTuple)
                                {
                                    int lcFp = Array.IndexOf(chipChArr, cFp);
                                    if ((ownerPerNote || needsConflictOverride) && lcFp < maxTriggerLc)
                                        continue;
                                    if (chRows[cFp][rStart].Cmd == Gt2Constants.CmdNone &&
                                        (cFp == chipChArr[ownerIdx] || lcFp == maxTriggerLc || !StartsPerNoteFilter(cFp, rStart)))
                                    {
                                        chRows[cFp][rStart].Cmd = Gt2Constants.CmdSetFilterPtr;
                                        chRows[cFp][rStart].Data = (byte)placedFp;
                                        placed = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (placed || (ownerStartsSameExactFp && !needsConflictOverride))
                        {
                            prevPlacedFp = targetFp;
                            secTransRows.Add(rStart);
                        }
                        else if (needsConflictOverride && maxTriggerFp > 0)
                        {
                            // Hardware GT2 executed the highest-channel conflicting note-on FtPtr on tick 0;
                            // synchronize prevPlacedFp so later segments never assume targetFp stayed loaded.
                            prevPlacedFp = maxTriggerFp;
                        }
                        else if (ownerLoadedFp > 0)
                        {
                            // Hardware GT2 executed ownerInst.FtPtr on rStart even though FX columns were occupied;
                            // keep prevPlacedFp synchronized so later rows never fade from a stale earlier instrument.
                            prevPlacedFp = ownerLoadedFp;
                        }
                        if (!ownerPerNote)
                        {
                            hasAnyFp = true;
                            for (int rk = rStart; rk < rEnd; rk++)
                                secFpByRow[rk] = targetFp;
                        }
                    }
                    else if (prevPlacedFp > 0)
                    {
                        // Physically, $D417 bypass is only needed when an actually active, unfiltered voice
                        // would otherwise be routed through prevPlacedFp's voice mask. Holding prevPlacedFp across
                        // silent gaps avoids audible $D417 switching clicks and unwanted filter-sweep re-triggers.
                        // Furthermore, if another voice on the chip is still ringing in its filtered release tail,
                        // narrow the routing mask instead of firing global [90:00] bypass (prevents organ-swell noise tails).
                        var prevInfo = ParseFtProg(prevPlacedFp);
                        int prevMask = prevInfo is not null ? (prevInfo.ResMask & 0x07) : 0x07;
                        int unfilteredActiveMask = 0;
                        int releaseProtectedMask = 0;
                        for (int lc = 0; lc < 3; lc++)
                        {
                            int bit = 1 << lc;
                            if ((prevMask & bit) == 0)
                                continue;
                            if (rowActive[rStart, lc])
                            {
                                if (activeDrySub[lc] > 0 || segOrigFp[t, lc] == 0)
                                    unfilteredActiveMask |= bit;
                            }
                            else if (rStart < filteredReleaseUntilRow[lc])
                            {
                                releaseProtectedMask |= bit;
                            }
                        }
                        if (unfilteredActiveMask != 0)
                        {
                            int narrowedMask = prevMask & ~unfilteredActiveMask;
                            int emitFp = 0;
                            int nextPrevFp = 0;
                            if ((narrowedMask & releaseProtectedMask) != 0)
                            {
                                int narrowedFp = GetOrCreateMaskedFp(prevPlacedFp, (byte)narrowedMask);
                                // Require narrowedFp != prevPlacedFp so FT overflow (which returns baseFp unchanged)
                                // falls through cleanly to GetOrCreateBypassFp() instead of leaving dry voices filtered.
                                if (narrowedFp > 0 && narrowedFp != prevPlacedFp && narrowedFp <= Gt2Constants.MaxTableRows)
                                {
                                    emitFp = narrowedFp;
                                    nextPrevFp = narrowedFp;
                                }
                            }
                            if (emitFp == 0)
                                emitFp = GetOrCreateBypassFp();

                            if (emitFp > 0 && emitFp <= Gt2Constants.MaxTableRows)
                            {
                                foreach (int cFp in chipRevTuple)
                                {
                                    if (chRows[cFp][rStart].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, rStart))
                                    {
                                        chRows[cFp][rStart].Cmd = Gt2Constants.CmdSetFilterPtr;
                                        chRows[cFp][rStart].Data = (byte)emitFp;
                                        secTransRows.Add(rStart);
                                        break;
                                    }
                                }
                            }
                            prevPlacedFp = nextPrevFp;
                        }
                    }

                    // Track which voices were actively routed through the hardware filter on this segment
                    // so their release tails are protected on subsequent key-off rows.
                    var curHwInfo = prevPlacedFp > 0 ? ParseFtProg(prevPlacedFp) : null;
                    int curHwMask = curHwInfo is not null ? (curHwInfo.ResMask & 0x07) : 0;
                    for (int lc = 0; lc < 3; lc++)
                    {
                        bool filtAct = rowActive[rStart, lc] && segOrigFp[t, lc] > 0 && (curHwMask & (1 << lc)) != 0 && activeDrySub[lc] == 0;
                        prevRowWasFilteredActive[lc] = filtAct;
                        if (filtAct)
                        {
                            int iid = rowInst[rStart, lc];
                            if (iid >= 1 && iid <= instruments.Count)
                                lastFilteredInstR[lc] = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(instruments[iid - 1], tables).Sr & 0x0F;
                        }
                    }
                }
            }
        }

        if (!viterbiApplied)
        {
            var rowDesiredFp = new int[totalRows];

            int lastSeenFp = 0;
            int? firstCh0MelR = null;
            for (int r = 0; r < totalRows; r++)
            {
                if (effSecFtMap is not null && effSecFtMap.TryGetValue(getSecIdFn(r), out int secVal) && secVal > 0)
                {
                    rowDesiredFp[r] = secVal;
                    continue;
                }
                int ins0 = chRows[c0][r].Inst;
                if (ins0 > 0 &&
                    !instruments[ins0 - 1].IsPercussionTransient &&
                    !instruments[ins0 - 1].IsChord &&
                    !(instruments[ins0 - 1].IsPerNoteFilter && instruments[ins0 - 1].FtPtr > 0) &&
                    (!instruments[ins0 - 1].IsAutotunedPerc || origInstFp.GetValueOrDefault(ins0, 0) > 0))
                {
                    firstCh0MelR ??= r;
                    lastSeenFp = origInstFp.GetValueOrDefault(ins0, 0);
                }
                if ((chActiveEv[c0][r] is null && ins0 == 0) || (ins0 > 0 && lastSeenFp == 0))
                {
                    foreach (int cF in new[] { c1, c2 })
                    {
                        int insF = chRows[cF][r].Inst;
                        if (insF > 0
                            && !(instruments[insF - 1].IsPercussion && drumSubLayerIds.Contains(insF))
                            && !(instruments[insF - 1].IsPerNoteFilter && instruments[insF - 1].FtPtr > 0)
                            && origInstFp.GetValueOrDefault(insF, 0) > 0)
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

            if (totalRows > 0)
            {
                // Track active voice instruments across contiguous non-zero desired-FP runs so
                // explicitly dry (Dry1v / DryTwin) voices never inherit chip-wide $D417 bits (0x07)
                // when no Viterbi DryTwin pass ran on this chip.
                var runActiveInst = new int[totalRows, 3];
                var curInstRun = new int[3];
                var curActRun = new bool[3];
                for (int r = 0; r < totalRows; r++)
                {
                    for (int lc = 0; lc < 3; lc++)
                    {
                        var row = chRows[chipChArr[lc]][r];
                        if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                        {
                            if (row.Inst > 0)
                                curInstRun[lc] = row.Inst;
                            curActRun[lc] = curInstRun[lc] > 0;
                        }
                        else if (row.Note == Gt2Constants.NoteKeyOff)
                        {
                            curActRun[lc] = false;
                        }
                        else if (row.Note == Gt2Constants.NoteKeyOn && curInstRun[lc] > 0)
                        {
                            curActRun[lc] = true;
                        }
                        runActiveInst[r, lc] = curActRun[lc] ? curInstRun[lc] : 0;
                    }
                }

                int runStart = 0;
                while (runStart < totalRows)
                {
                    int runFp = rowDesiredFp[runStart];
                    int runEnd = runStart + 1;
                    while (runEnd < totalRows && rowDesiredFp[runEnd] == runFp)
                        runEnd++;
                    if (runFp > 0)
                    {
                        var drySeen = new bool[3];
                        var nonDrySeen = new bool[3];
                        for (int r = runStart; r < runEnd; r++)
                        {
                            for (int lc = 0; lc < 3; lc++)
                            {
                                int insId = runActiveInst[r, lc];
                                if (insId <= 0 || insId > instruments.Count)
                                    continue;
                                var insD = instruments[insId - 1];
                                if (insD.IsRingmodModulator)
                                    continue;
                                if (insD.IsPercussion)
                                {
                                    if (FilterMaskAndCoherencePrimitives.IsEffectivelyDryInstrument(insId, insD, origInstFp)
                                        || drumSubLayerIds.Contains(insId))
                                        drySeen[lc] = true;
                                    else
                                        nonDrySeen[lc] = true;
                                    continue;
                                }
                                if (IsExplicitlyDryInst(insId, insD))
                                    drySeen[lc] = true;
                                else
                                    nonDrySeen[lc] = true;
                            }
                        }
                        int strippedFp = StripDryOnlyMaskBits(runFp, drySeen, nonDrySeen);
                        if (strippedFp != runFp)
                        {
                            for (int r = runStart; r < runEnd; r++)
                                rowDesiredFp[r] = strippedFp;
                        }
                    }
                    runStart = runEnd;
                }
            }

            int initFp = totalRows > 0 ? rowDesiredFp[0] : 0;
            int activeFp = initFp;
            int lastFpChangeR = initFp > 0 ? 0 : -24;
            hasAnyFp = rowDesiredFp.Any(fp => fp > 0);
            int r0Fp = initFp > 0 ? initFp : ((totalRows > 0 && hasAnyFp) ? GetOrCreateBypassFp() : 0);

            if (r0Fp > 0 && r0Fp <= Gt2Constants.MaxTableRows)
            {
                bool placedInit = false;
                foreach (int cFp in chipRevTuple)
                {
                    if (chRows[cFp][0].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, 0))
                    {
                        chRows[cFp][0].Cmd = Gt2Constants.CmdSetFilterPtr;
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
                        if (prevCmd == Gt2Constants.CmdSetSr && insR0 > 0)
                        {
                            var usedSet = new HashSet<int>();
                            foreach (var chX in chRows)
                                foreach (var rx in chX)
                                    if (rx.Inst > 0) usedSet.Add(rx.Inst);
                            if (usedSet.Count < byte.MaxValue && instruments.Count < byte.MaxValue)
                            {
                                var srcIns = instruments[insR0 - 1];
                                var cloneIns = srcIns.Clone();
                                cloneIns.Id = instruments.Count + 1;
                                cloneIns.Sr = prevArg;
                                cloneIns.AutoVariantRule = null;
                                cloneIns.DualLayerInstId = 0;
                                cloneIns.ExtraLayers = null;
                                cloneIns.BakedFromInstId = srcIns.BakedFromInstId > 0 ? srcIns.BakedFromInstId : srcIns.Id;
                                instruments.Add(cloneIns);
                                chRows[cFb][0].Inst = (byte)cloneIns.Id;
                            }
                            else if (totalRows > 1 && chRows[cFb][1].Cmd == Gt2Constants.CmdNone)
                            {
                                chRows[cFb][1].Cmd = Gt2Constants.CmdSetSr;
                                chRows[cFb][1].Data = prevArg;
                            }
                        }
                        chRows[cFb][0].Cmd = Gt2Constants.CmdSetFilterPtr;
                        chRows[cFb][0].Data = (byte)r0Fp;
                    }
                }
            }

            Array.Fill(secFpByRow, initFp);
            if (r0Fp > 0 && r0Fp <= Gt2Constants.MaxTableRows)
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
                                      !instruments[ins0R - 1].IsPercussion &&
                                      !instruments[ins0R - 1].IsChord &&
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
                            if (fadeFp > 0 && fadeFp <= Gt2Constants.MaxTableRows)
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
                                    var chOrder = chipRevTuple.OrderBy(ck => (chRows[ck][rTry].Note >= Gt2Constants.NoteMin && chRows[ck][rTry].Note <= Gt2Constants.NoteMax) ? 1 : 0);
                                    foreach (int cFp in chOrder)
                                    {
                                        byte fxCur = chRows[cFp][rTry].Cmd;
                                        bool canUse = fxCur == Gt2Constants.CmdNone || (allowStealSr && fxCur == Gt2Constants.CmdSetSr);
                                        if (canUse && !StartsPerNoteFilter(cFp, rTry))
                                        {
                                            chRows[cFp][rTry].Cmd = Gt2Constants.CmdSetFilterPtr;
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

            ApplyFilterBreathing();

            if (hasAnyFp && totalRows >= 8 && ftLRef.Count < 235)
            {
                var ftRouteCache = new Dictionary<(int Mode, int NewResMask, int LoopDst), int>();
                var ftPluckCache = new Dictionary<(int StartC, int TicksP, byte DeltaP, int SnapC, int LoopDst), int>();

                int GetLoopDst(int baseFp)
                {
                    if (baseFp < ftLRef.Count && ftLRef[baseFp] == 0x00)
                        return (baseFp + 1 < ftLRef.Count && ftLRef[baseFp + 1] != Gt2Constants.TableEndJump) ? (baseFp + 2) : 0;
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
                    ftLRef.Add((byte)(infoR.Mode & 0xFF));
                    ftRRef.Add((byte)(newResMask & 0xFF));
                    tables.AppendFtJump(loopDst);
                    ftRouteCache[ck] = rPtr;
                    return rPtr;
                }

                int GetPluckFp(int baseFp, int baseC, int effMaxC)
                {
                    var infoP = ParseFtProg(baseFp);
                    if (infoP is null || infoP.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                        return 0;
                    int startC = Math.Min(effMaxC, baseC + 18);
                    int diffP = startC - baseC;
                    if (diffP < 6)
                        return 0;
                    int loopDst = GetLoopDst(baseFp);
                    int ticksTarget = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(3.0 * msScale)));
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
                            stepP = Math.Max(1, Math.Min(127, MusicMath.RoundToInt(diffP / (double)ticksTarget)));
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
                    tables.AppendFtJump(loopDst);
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
                        if (evM is not null && !evM.IsReverbEcho)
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
                                    foreach (int cFp in chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= Gt2Constants.NoteMin && chRows[ck][r].Note <= Gt2Constants.NoteMax) ? 1 : 0))
                                    {
                                        if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                                        {
                                            chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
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
                        if (actM != 0 && (actM & baseMask) != 0 && baseFp > 0 && baseFp <= Gt2Constants.MaxTableRows)
                        {
                            foreach (int cFp in chipRevTuple.OrderBy(ck => (chRows[ck][r].Note >= Gt2Constants.NoteMin && chRows[ck][r].Note <= Gt2Constants.NoteMax) ? 1 : 0))
                            {
                                if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                                {
                                    chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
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
                    bool is6581P = DualSid.Is6581(sidModel);
                    int maxCP = is6581P ? 0xEC : 0xE4;
                    int lastPluckR = -16;
                    for (int r = 0; r < totalRows; r++)
                    {
                        if (chRows[c2][r].Note < Gt2Constants.NoteMin || chRows[c2][r].Note > Gt2Constants.NoteMax)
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
                        if (infoP is null || infoP.Mode is not (Gt2Constants.FilterLp or Gt2Constants.FilterLpBp))
                            continue;
                        var ev2P = chActiveEv[c2][r];
                        if (ev2P is null || ev2P.IsReverbEcho || ev2P.IsDrum)
                            continue;
                        int effMaskP = infoP.ResMask & 0x07;
                        if ((effMaskP & 0x04) == 0)
                            continue;
                        bool bassOwnsFilter = effMaskP == 0x04;
                        bool melSilent = chActiveEv[c0][r] is null &&
                                         chActiveEv[c1][r] is null &&
                                         !(chRows[c0][r].Note >= Gt2Constants.NoteMin && chRows[c0][r].Note <= Gt2Constants.NoteMax) &&
                                         !(chRows[c1][r].Note >= Gt2Constants.NoteMin && chRows[c1][r].Note <= Gt2Constants.NoteMax);
                        bool exposedBassAccent = ev2P.Dyn >= 0.80 && melSilent;
                        if (!(bassOwnsFilter || exposedBassAccent))
                            continue;
                        int pluckFp = GetPluckFp(baseFp, infoP.Cutoff, Math.Max(maxCP, infoP.Cutoff));
                        if (pluckFp <= 0)
                            continue;
                        foreach (int cFp in chipRevTuple)
                        {
                            if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && !StartsPerNoteFilter(cFp, r))
                            {
                                chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                                chRows[cFp][r].Data = (byte)pluckFp;
                                lastPluckR = r;
                                break;
                            }
                        }
                    }
                }
            }
        }

        // Stage 3.2 Chip-Global GT2 Per-Note Filter Mask Budget:
        // Enforce hardware-legal $D417 voice masks on all per-note filtered instruments (ins.FtPtr > 0)
        // on this chip so an unmasked 0x07 instrument never routes sustaining Dry1v / dry-percussion /
        // incompatible voices through its filter, while preserving bitwise-union masks across simultaneously
        // compatible filtered voices (preventing $D417 bit cancellation).
        if (totalRows > 0)
        {
            // 1. Track active instrument and audible release-tail window on every local channel (lc = 0..2) of this chip.
            var chipActiveInst = new int[totalRows, 3];
            var chipAudibleInst = new int[totalRows, 3];
            var chipCurInst = new int[3];
            var chipCurAct = new bool[3];
            var chipNoteStartRow = new int[3];
            var chipRelUntilRow = new int[3];
            double effSecPerRowMask = secPerRow > 1e-4 ? secPerRow : 0.08;
            ReadOnlySpan<double> relSecMaskTable = SidRelSecTable;
            for (int r = 0; r < totalRows; r++)
            {
                for (int lc = 0; lc < 3; lc++)
                {
                    var row = chRows[chipChArr[lc]][r];
                    if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    {
                        if (row.Inst > 0)
                            chipCurInst[lc] = row.Inst;
                        chipCurAct[lc] = chipCurInst[lc] > 0;
                        chipNoteStartRow[lc] = r;
                        chipRelUntilRow[lc] = 0;
                    }
                    else if (row.Note == Gt2Constants.NoteKeyOff)
                    {
                        if (chipCurAct[lc] && chipCurInst[lc] >= 1 && chipCurInst[lc] <= instruments.Count)
                        {
                            var (effAd, effSr) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(instruments[chipCurInst[lc] - 1], tables);
                            int effS = (effSr >> 4) & 0x0F;
                            int effR = Math.Clamp(effSr & 0x0F, 0, 15);
                            double heldSec = Math.Max(0, r - chipNoteStartRow[lc]) * effSecPerRowMask;
                            double attackSec = FilterMaskAndCoherencePrimitives.SidAttackSecTable[Math.Clamp((effAd >> 4) & 0x0F, 0, 15)];
                            double decaySec = relSecMaskTable[Math.Clamp(effAd & 0x0F, 0, 15)];
                            bool alreadyDecayed = effS == 0 && heldSec >= attackSec + decaySec;
                            if (!alreadyDecayed)
                            {
                                int relRows = Math.Clamp((int)Math.Ceiling(relSecMaskTable[effR] / effSecPerRowMask), 1, Math.Max(1, totalRows));
                                chipRelUntilRow[lc] = Math.Max(chipRelUntilRow[lc], r + relRows);
                            }
                        }
                        chipCurAct[lc] = false;
                    }
                    else if (row.Note == Gt2Constants.NoteKeyOn && chipCurInst[lc] > 0)
                    {
                        chipCurAct[lc] = true;
                        chipNoteStartRow[lc] = r;
                        chipRelUntilRow[lc] = 0;
                    }
                    chipActiveInst[r, lc] = chipCurAct[lc] ? chipCurInst[lc] : 0;
                    chipAudibleInst[r, lc] = chipCurAct[lc]
                        ? chipCurInst[lc]
                        : (r < chipRelUntilRow[lc] ? chipCurInst[lc] : 0);
                }
            }

            // 2. Determine global chip usage of every instrument across ALL chips
            //    so in-place ins.FtPtr narrowing never corrupts another chip sharing the same instId.
            var instChipSet = new Dictionary<int, HashSet<int>>();
            for (int chAll = 0; chAll < chRows.Length; chAll++)
            {
                int chipOfCh = chAll / 3;
                int curAllInst = 0;
                for (int r = 0; r < totalRows; r++)
                {
                    var rowAll = chRows[chAll][r];
                    if (rowAll.Inst > 0)
                        curAllInst = rowAll.Inst;
                    if (rowAll.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && curAllInst > 0)
                    {
                        if (!instChipSet.TryGetValue(curAllInst, out var cSet))
                        {
                            cSet = [];
                            instChipSet[curAllInst] = cSet;
                        }
                        cSet.Add(chipOfCh);
                    }
                }
            }

            // 3. Collect desired hardware-legal 3-bit masks per (instId, lc, row) for all per-note filtered triggers on this chip.
            var triggerDesiredMasks = new List<(int Row, int Lc, int InstId, int BaseFp, byte DesiredMask)>();
            var instDistinctMasks = new Dictionary<int, HashSet<byte>>();
            Span<bool> wantsFiltSpan = stackalloc bool[3];
            Span<bool> explDrySpan = stackalloc bool[3];

            for (int r = 0; r < totalRows; r++)
            {
                for (int lc = 0; lc < 3; lc++)
                {
                    int ch = chipChArr[lc];
                    var row = chRows[ch][r];
                    if (row.Note is < Gt2Constants.NoteMin or > Gt2Constants.NoteMax || row.Cmd == Gt2Constants.CmdTonePorta)
                        continue;
                    int instId = chipActiveInst[r, lc];
                    if (instId < 1 || instId > instruments.Count)
                        continue;
                    var ins = instruments[instId - 1];
                    if (ins.IsPercussion && drumSubLayerIds.Contains(instId))
                        continue;
                    if (ins.FtPtr <= 0 || ins.FtPtr > ftLRef.Count)
                        continue;
                    byte hdrL = ftLRef[ins.FtPtr - 1];
                    if (hdrL < 0x80 || hdrL == Gt2Constants.TableEndJump)
                        continue;

                    TryGetFilterHardwareProps(ins.FtPtr, out byte ownMode, out int ownCut, out byte ownRes, out bool ownSweep);
                    wantsFiltSpan.Clear();
                    explDrySpan.Clear();
                    wantsFiltSpan[lc] = true;

                    // Inspect sustaining voices on the other two channels across this note's FULL audible span
                    // (without an arbitrary 16-row cutoff, and continuing across CmdTonePorta legato rows).
                    int spanEnd = totalRows;
                    for (int rr = r + 1; rr < totalRows; rr++)
                    {
                        var nr = chRows[ch][rr];
                        if (nr.Note == Gt2Constants.NoteKeyOff
                            || (nr.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                                && nr.Cmd != Gt2Constants.CmdTonePorta))
                        {
                            spanEnd = rr;
                            break;
                        }
                    }

                    for (int otherLc = 0; otherLc < 3; otherLc++)
                    {
                        if (otherLc == lc)
                            continue;
                        bool otherSawCompat = false;
                        bool otherSawDryOrIncompat = false;
                        for (int rr = r; rr < spanEnd; rr++)
                        {
                            int oInstId = chipAudibleInst[rr, otherLc];
                            if (oInstId < 1 || oInstId > instruments.Count)
                                continue;
                            var oIns = instruments[oInstId - 1];
                            if (oIns.IsRingmodModulator)
                                continue;
                            int oFp = oIns.FtPtr > 0 ? oIns.FtPtr : origInstFp.GetValueOrDefault(oInstId, 0);
                            if (oFp <= 0 || IsExplicitlyDryInst(oInstId, oIns))
                            {
                                otherSawDryOrIncompat = true;
                                continue;
                            }
                            if (TryGetFilterHardwareProps(oFp, out byte oMode, out int oCut, out byte oRes, out bool oSweep)
                                && FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                    ownMode, ownCut, ownRes, ownSweep,
                                    oMode, oCut, oRes, oSweep,
                                    maxCutoffOctaves: 0.35, maxResDelta: 3,
                                    is6581: DualSid.Is6581(sidModel)))
                            {
                                otherSawCompat = true;
                            }
                            else
                            {
                                otherSawDryOrIncompat = true;
                            }
                        }

                        if (otherSawCompat && !otherSawDryOrIncompat)
                            wantsFiltSpan[otherLc] = true;
                        else if (otherSawDryOrIncompat)
                            explDrySpan[otherLc] = true;
                    }

                    byte desiredMask = FilterMaskAndCoherencePrimitives.ComputeUnionFilterMask(wantsFiltSpan, explDrySpan);
                    if (desiredMask == 0)
                        desiredMask = (byte)(1 << lc);

                    triggerDesiredMasks.Add((r, lc, instId, ins.FtPtr, desiredMask));
                    if (!instDistinctMasks.TryGetValue(instId, out var mSet))
                    {
                        mSet = [];
                        instDistinctMasks[instId] = mSet;
                    }
                    mSet.Add(desiredMask);
                }
            }

            // 4. Apply the 3 hardware-legal strategies:
            //    (1) Exclusive single-chip single-mask owner (1 << lc) or (2) consistent union mask -> static ins.FtPtr narrowing.
            //    (3) Channel-rotating / context-varying / multi-chip shared owner -> reuse or create per-(hardware, mask) clone (<= 7 masks per base, <= 255 pre-pruner insts),
            //        else dynamic 0x0A strictly on free FX rows (never displacing portamento/vibrato/ADSR).
            var inPlaceHandledInsts = new HashSet<int>();
            foreach (var (instId, mSet) in instDistinctMasks)
            {
                if (mSet.Count != 1)
                    continue;
                int chipUseCnt = instChipSet.TryGetValue(instId, out var cSet) ? cSet.Count : 1;
                if (chipUseCnt > 1)
                    continue;
                byte singleMask = mSet.First();
                var ins = instruments[instId - 1];
                byte curMask = (byte)(ftRRef[ins.FtPtr - 1] & 0x07);
                if (curMask != singleMask)
                {
                    int narrowedFp = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
                        tables, ins.FtPtr, singleMask, viterbiMaskCloneCache, int.MaxValue);
                    if (narrowedFp > 0)
                        ins.FtPtr = narrowedFp;
                }
                inPlaceHandledInsts.Add(instId);
            }

            var instMaskCloneCache = new Dictionary<(int BaseInstId, byte Mask), int>();
            var activeEmittedInstByLc = new int[3];

            int FindExistingMaskClone(InstrumentDef template, int targetFp, int expectedBaseInstId)
            {
                for (int idx = 0; idx < instruments.Count; idx++)
                {
                    var cand = instruments[idx];
                    if (cand.Id == template.Id
                        || subLayerIds.Contains(cand.Id)
                        || cand.FtPtr != targetFp
                        || cand.BakedFromInstId != expectedBaseInstId
                        || cand.DrumLayerInstId != template.DrumLayerInstId
                        || cand.Ad != template.Ad
                        || cand.Sr != template.Sr
                        || cand.WtPtr != template.WtPtr
                        || cand.PtPtr != template.PtPtr
                        || cand.StPtr != template.StPtr
                        || cand.FirstWave != template.FirstWave
                        || cand.GateTimer != template.GateTimer
                        || cand.VibDelay != template.VibDelay
                        || cand.MaxWtRel != template.MaxWtRel
                        || cand.PrimaryLayerVol != template.PrimaryLayerVol
                        || cand.BaseProg != template.BaseProg
                        || cand.IsPerNoteFilter != template.IsPerNoteFilter
                        || cand.IsPercussionTransient != template.IsPercussionTransient
                        || cand.IsAutotunedPerc != template.IsAutotunedPerc
                        || cand.IsAutotunedMelodic != template.IsAutotunedMelodic
                        || cand.IsUnpitchedPerc != template.IsUnpitchedPerc
                        || cand.IsNonTransposable != template.IsNonTransposable
                        || cand.IsWtScaled != template.IsWtScaled
                        || cand.IsExplicitlyDryLayer != template.IsExplicitlyDryLayer
                        || cand.IsSongLocalCombo != template.IsSongLocalCombo
                        || cand.IsChord != template.IsChord
                        || cand.IsRingmodCarrier != template.IsRingmodCarrier
                        || cand.IsRingmodModulator != template.IsRingmodModulator
                        || cand.AutotuneRmVariant != template.AutotuneRmVariant
                        || !string.Equals(cand.SidFontEntryId, template.SidFontEntryId, StringComparison.Ordinal)
                        || !string.Equals(cand.SidFontCellKey, template.SidFontCellKey, StringComparison.Ordinal)
                        || !string.Equals(cand.SidFontTierKind, template.SidFontTierKind, StringComparison.Ordinal)
                        || cand.AutoVariantRule is not null
                        || cand.DualLayerInstId != 0
                        || cand.ExtraLayers is { Count: > 0 })
                    {
                        continue;
                    }
                    return cand.Id;
                }
                return 0;
            }

            foreach (var (r, lc, instId, baseFp, desiredMask) in triggerDesiredMasks)
            {
                int ch = chipChArr[lc];
                if (chRows[ch][r].Inst > 0)
                    activeEmittedInstByLc[lc] = chRows[ch][r].Inst;

                if (inPlaceHandledInsts.Contains(instId))
                {
                    if (chRows[ch][r].Inst == 0 && activeEmittedInstByLc[lc] != instId)
                    {
                        chRows[ch][r].Inst = (byte)instId;
                        activeEmittedInstByLc[lc] = instId;
                    }
                    continue;
                }
                var ins = instruments[instId - 1];
                if (ins.FtPtr < 1 || ins.FtPtr > ftRRef.Count)
                    continue;
                byte curMask = (byte)(ftRRef[ins.FtPtr - 1] & 0x07);
                if (curMask == desiredMask)
                {
                    if (chRows[ch][r].Inst == 0 && activeEmittedInstByLc[lc] != instId)
                    {
                        chRows[ch][r].Inst = (byte)instId;
                        activeEmittedInstByLc[lc] = instId;
                    }
                    continue;
                }

                var cloneKey = (instId, desiredMask);
                int baseInstId = ins.BakedFromInstId > 0 ? ins.BakedFromInstId : instId;
                int cloneId = 0;
                if (instMaskCloneCache.TryGetValue(cloneKey, out int cachedClone))
                {
                    cloneId = cachedClone;
                }
                else
                {
                    // Allow reusing existing clones even at instruments.Count == byte.MaxValue without growing FTBL;
                    // create new clones for all 7 hardware-legal 3-bit masks (0x01..0x07) while below byte.MaxValue.
                    int maskedFp = instruments.Count < byte.MaxValue
                        ? FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
                            tables, baseFp, desiredMask, viterbiMaskCloneCache, int.MaxValue)
                        : (viterbiMaskCloneCache.TryGetValue((baseFp, desiredMask), out int cachedFp) ? cachedFp : 0);
                    if (maskedFp != baseFp && maskedFp > 0)
                    {
                        int existingId = FindExistingMaskClone(ins, maskedFp, baseInstId);
                        if (existingId > 0)
                        {
                            cloneId = existingId;
                            instMaskCloneCache[cloneKey] = cloneId;
                        }
                        else if (instruments.Count < byte.MaxValue)
                        {
                            var clone = ins.Clone();
                            clone.Id = instruments.Count + 1;
                            clone.FtPtr = maskedFp;
                            clone.AutoVariantRule = null;
                            clone.DualLayerInstId = 0;
                            clone.ExtraLayers = null;
                            clone.BakedFromInstId = baseInstId;
                            instruments.Add(clone);
                            cloneId = clone.Id;
                            instMaskCloneCache[cloneKey] = cloneId;
                        }
                    }
                }

                if (cloneId > 0)
                {
                    chRows[ch][r].Inst = (byte)cloneId;
                    activeEmittedInstByLc[lc] = cloneId;
                }
                else
                {
                    // Restore base inst if an earlier note on this channel had switched to a different clone.
                    if (chRows[ch][r].Inst == 0 && activeEmittedInstByLc[lc] != instId)
                    {
                        chRows[ch][r].Inst = (byte)instId;
                        activeEmittedInstByLc[lc] = instId;
                    }
                    // Fallback when 63-instrument budget is full: emit dynamic 0x0A strictly on a free FX row
                    // at channel >= lc (GT2 c0->c1->c2 tick order) with a 1-byte-safe FT pointer (<= 255).
                    int fxFp = GetOrCreateMaskedFp(baseFp, desiredMask);
                    if (fxFp >= 1 && fxFp <= Gt2Constants.MaxTableRows && fxFp != baseFp)
                    {
                        bool emittedFx = false;
                        foreach (int cFp in chipRevTuple)
                        {
                            int lcFp = Array.IndexOf(chipChArr, cFp);
                            if (lcFp < lc)
                                continue;
                            if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone && (cFp == ch || !StartsPerNoteFilter(cFp, r)))
                            {
                                chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                                chRows[cFp][r].Data = (byte)fxFp;
                                emittedFx = true;
                                break;
                            }
                        }
                        if (!emittedFx)
                        {
                            foreach (int cFp in chipRevTuple)
                            {
                                int lcFp = Array.IndexOf(chipChArr, cFp);
                                if (lcFp < lc)
                                    continue;
                                if (chRows[cFp][r].Cmd == Gt2Constants.CmdSetSr && (cFp == ch || !StartsPerNoteFilter(cFp, r)))
                                {
                                    chRows[cFp][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                                    chRows[cFp][r].Data = (byte)fxFp;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            // 5. Reconcile any same-row 0x0A on a higher channel (GT2 c0->c1->c2 tick order) that would
            //    override a Stage-3.2 narrowed per-note FtPtr with a wider mask (e.g. including silent/dry bits)
            //    when no Viterbi pass placed an intentional override.
            if (!viterbiApplied)
            {
                foreach (var (r, lc, instId, _, desiredMask) in triggerDesiredMasks)
                {
                    int ch = chipChArr[lc];
                    int effRowInst = chRows[ch][r].Inst > 0 ? chRows[ch][r].Inst : instId;
                    if (effRowInst < 1 || effRowInst > instruments.Count)
                        continue;
                    int effFp = instruments[effRowInst - 1].FtPtr;
                    if (effFp < 1 || effFp > ftRRef.Count || (ftRRef[effFp - 1] & 0x07) != desiredMask)
                        continue;

                    TryGetFilterHardwareProps(effFp, out byte effMode, out int effCut, out byte effRes, out bool effSweep);
                    for (int otherLc = lc; otherLc < 3; otherLc++)
                    {
                        int otherCh = chipChArr[otherLc];
                        if (chRows[otherCh][r].Cmd != Gt2Constants.CmdSetFilterPtr || chRows[otherCh][r].Data == 0)
                            continue;
                        int cmdFp = chRows[otherCh][r].Data;
                        if (cmdFp < 1 || cmdFp > ftRRef.Count)
                            continue;
                        byte cmdMask = (byte)(ftRRef[cmdFp - 1] & 0x07);
                        if (cmdMask == desiredMask)
                            continue;
                        if (TryGetFilterHardwareProps(cmdFp, out byte cMode, out int cCut, out byte cRes, out bool cSweep)
                            && FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
                                effMode, effCut, effRes, effSweep,
                                cMode, cCut, cRes, cSweep,
                                maxCutoffOctaves: 0.35, maxResDelta: 3,
                                is6581: DualSid.Is6581(sidModel)))
                        {
                            // Narrowed per-note FtPtr already sets the exact hardware-legal mask on this row.
                            chRows[otherCh][r].Cmd = Gt2Constants.CmdNone;
                            chRows[otherCh][r].Data = 0;
                        }
                    }
                }
            }
        }

        // Post-Stage-3.2 hardware $D417 cleanup & dry-drum un-trapping pass:
        // Simulate exact GT2 c0 -> c1 -> c2 tick-0 $D417 state across all rows to
        // (a) eliminate redundant 0x0A commands on non-per-note rows when hardware already holds identical state, and
        // (b) un-trap explicitly dry notes/drums (FtPtr == 0) still covered by a lingering $D417 routing mask.
        if (totalRows > 0)
        {
            int curHwFp = 0;
            int curHwMask = 0;
            byte curHwMode = 0;
            int curHwCut = -1;
            byte curHwRes = 0;
            bool curHwHasSweep = false;
            var simInstByLc = new int[3];
            var simActiveByLc = new bool[3];

            for (int r = 0; r < totalRows; r++)
            {
                int postRowFp = curHwFp;
                int postRowMask = curHwMask;
                byte postRowMode = curHwMode;
                int postRowCut = curHwCut;
                byte postRowRes = curHwRes;
                bool postRowHasSweep = curHwHasSweep;

                bool anyPerNoteTriggerOnRow = false;
                int lastPerNoteLcOnRow = -1;
                int dryTriggeredMask = 0;
                int drySustainingMask = 0;
                bool stoppedOnRow = false;

                int secFpR = secFpByRow[r];
                int secMaskR = (secFpR >= 1 && secFpR <= ftRRef.Count && ftLRef[secFpR - 1] >= 0x80 && ftLRef[secFpR - 1] != Gt2Constants.TableEndJump)
                    ? (ftRRef[secFpR - 1] & 0x07)
                    : 0;

                for (int lc = 0; lc < 3; lc++)
                {
                    int ch = chipChArr[lc];
                    var row = chRows[ch][r];
                    if (row.Inst > 0)
                        simInstByLc[lc] = row.Inst;

                    int effInst = simInstByLc[lc];
                    bool isNoteOn = row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
                        && row.Cmd != Gt2Constants.CmdTonePorta;
                    if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                        simActiveByLc[lc] = effInst > 0;
                    else if (row.Note == Gt2Constants.NoteKeyOff)
                        simActiveByLc[lc] = false;
                    else if (row.Note == Gt2Constants.NoteKeyOn && effInst > 0)
                        simActiveByLc[lc] = true;

                    if (isNoteOn && effInst >= 1 && effInst <= instruments.Count)
                    {
                        var ins = instruments[effInst - 1];
                        if (ins.FtPtr > 0)
                        {
                            anyPerNoteTriggerOnRow = true;
                            lastPerNoteLcOnRow = lc;
                            if (TryGetFilterHardwareProps(ins.FtPtr, out byte nMode, out int nCut, out byte nRes, out bool nSweep))
                            {
                                postRowFp = ins.FtPtr;
                                postRowMask = ftRRef[ins.FtPtr - 1] & 0x07;
                                postRowMode = nMode;
                                postRowCut = nCut;
                                postRowRes = nRes;
                                postRowHasSweep = nSweep;
                            }
                        }
                        else if ((!ins.IsRingmodModulator
                                && (IsExplicitlyDryInst(effInst, ins)
                                    || FilterMaskAndCoherencePrimitives.IsEffectivelyDryInstrument(effInst, ins, origInstFp)))
                            || ins.IsPercussion)
                        {
                            bool routedBySec = secFpR > 0 && (secMaskR & (1 << lc)) != 0;
                            if (!routedBySec)
                                dryTriggeredMask |= 1 << lc;
                        }
                    }
                    else if (simActiveByLc[lc] && effInst >= 1 && effInst <= instruments.Count)
                    {
                        var ins = instruments[effInst - 1];
                        if (!ins.IsRingmodModulator
                            && (IsExplicitlyDryInst(effInst, ins)
                                || FilterMaskAndCoherencePrimitives.IsEffectivelyDryInstrument(effInst, ins, origInstFp)))
                        {
                            bool routedBySec = secFpR > 0 && (secMaskR & (1 << lc)) != 0;
                            if (!routedBySec)
                                drySustainingMask |= 1 << lc;
                        }
                    }

                    if (row.Cmd == Gt2Constants.CmdStopFilter)
                    {
                        // GT2 filter stop (0x0B xx) halts FTBL execution/sweeps; 0x00 leaves $D417 latched,
                        // non-zero overrides resonance/routing ($D417 = xx).
                        stoppedOnRow = true;
                        postRowHasSweep = false;
                        if (row.Data != 0)
                        {
                            postRowMask = row.Data & 0x07;
                            postRowRes = (byte)((row.Data >> 4) & 0x0F);
                        }
                    }
                    else if (row.Cmd == Gt2Constants.CmdSetFilterCutoff)
                    {
                        // GT2 0x0C xx writes $D416 cutoff directly, diverging from the active table state/sweep.
                        postRowCut = row.Data;
                        postRowHasSweep = false;
                        stoppedOnRow = true;
                    }
                    else if (row.Cmd == Gt2Constants.CmdSetFilterPtr)
                    {
                        if (row.Data == 0)
                        {
                            // GT2 0x0A 00 halts FTBL execution/sweeps while hardware $D417 remains latched.
                            stoppedOnRow = true;
                            postRowHasSweep = false;
                        }
                        else if (TryGetFilterHardwareProps(row.Data, out byte cMode, out int cCut, out byte cRes, out bool cSweep))
                        {
                            int cMask = ftRRef[row.Data - 1] & 0x07;
                            bool sameStaticState = !postRowHasSweep
                                && !cSweep
                                && cMask == postRowMask
                                && cMode == postRowMode
                                && cCut == postRowCut
                                && cRes == postRowRes;
                            bool sameActiveSweep = postRowHasSweep
                                && cSweep
                                && row.Data == postRowFp;
                            if (!anyPerNoteTriggerOnRow
                                && !stoppedOnRow
                                && postRowFp > 0
                                && (sameStaticState || sameActiveSweep))
                            {
                                chRows[ch][r].Cmd = Gt2Constants.CmdNone;
                                chRows[ch][r].Data = 0;
                            }
                            else
                            {
                                postRowFp = row.Data;
                                postRowMask = cMask;
                                postRowMode = cMode;
                                postRowCut = cCut;
                                postRowRes = cRes;
                                postRowHasSweep = cSweep;
                            }
                        }
                    }
                }

                int dryProtectMask = dryTriggeredMask | (anyPerNoteTriggerOnRow ? drySustainingMask : 0);
                if (dryProtectMask != 0 && postRowFp > 0 && (postRowMask & dryProtectMask) != 0)
                {
                    int safeMask = postRowMask & ~dryProtectMask;
                    if (safeMask == 0 && dryTriggeredMask == 0)
                    {
                        // Only a sustaining dry voice collided with a new per-note filter trigger;
                        // do not bypass the newly triggered filtered voice entirely.
                        safeMask = postRowMask;
                    }
                    int fixFp;
                    bool isMaskHold = false;
                    if (safeMask == postRowMask)
                    {
                        fixFp = 0;
                    }
                    else if (safeMask == 0)
                    {
                        fixFp = GetOrCreateBypassFp();
                    }
                    else if (postRowHasSweep)
                    {
                        // Avoid restarting a live sweep from FTBL step 0; a header-only [mode|0x80, res|mask, FF:00]
                        // updates $D417 while leaving the live $D415/$D416 cutoff untouched and halting the sweep.
                        fixFp = GetOrCreateMaskHoldFp(postRowMode, postRowRes, (byte)safeMask);
                        if (fixFp > 0 && fixFp <= Gt2Constants.MaxTableRows)
                            isMaskHold = true;
                        else
                            fixFp = GetOrCreateBypassFp();
                    }
                    else
                    {
                        fixFp = GetOrCreateMaskedFp(postRowFp, (byte)safeMask);
                        if (fixFp <= 0 || fixFp > Gt2Constants.MaxTableRows || fixFp == postRowFp)
                            fixFp = GetOrCreateBypassFp();
                    }

                    if (fixFp > 0 && fixFp <= Gt2Constants.MaxTableRows)
                    {
                        // Match GT2 c0->c1->c2 order and EnforceChipZeroFilterConflictsInternal (which keeps cmdPtrs[^1]):
                        // update the highest-channel existing 0x0A (>= lastPerNoteLcOnRow) in-place first, else pick a free slot.
                        int targetCh = -1;
                        foreach (int cFp in chipRevTuple)
                        {
                            int lcFp = Array.IndexOf(chipChArr, cFp);
                            if (lcFp < lastPerNoteLcOnRow)
                                continue;
                            if (chRows[cFp][r].Cmd == Gt2Constants.CmdSetFilterPtr)
                            {
                                targetCh = cFp;
                                break;
                            }
                        }
                        if (targetCh < 0)
                        {
                            foreach (int cFp in chipRevTuple)
                            {
                                int lcFp = Array.IndexOf(chipChArr, cFp);
                                if (lcFp < lastPerNoteLcOnRow)
                                    continue;
                                if (chRows[cFp][r].Cmd == Gt2Constants.CmdNone)
                                {
                                    targetCh = cFp;
                                    break;
                                }
                            }
                        }

                        if (targetCh >= 0)
                        {
                            chRows[targetCh][r].Cmd = Gt2Constants.CmdSetFilterPtr;
                            chRows[targetCh][r].Data = (byte)fixFp;
                            if (isMaskHold)
                            {
                                postRowFp = fixFp;
                                postRowMask = safeMask;
                                postRowCut = -1; // Live cutoff is unknown after halting a sweep mid-flight.
                                postRowHasSweep = false;
                            }
                            else if (TryGetFilterHardwareProps(fixFp, out byte fMode, out int fCut, out byte fRes, out bool fSweep))
                            {
                                postRowFp = fixFp;
                                postRowMask = ftRRef[fixFp - 1] & 0x07;
                                postRowMode = fMode;
                                postRowCut = fCut;
                                postRowRes = fRes;
                                postRowHasSweep = fSweep;
                            }
                        }
                    }
                }

                curHwFp = postRowFp;
                curHwMask = postRowMask;
                curHwMode = postRowMode;
                curHwCut = postRowCut;
                curHwRes = postRowRes;
                curHwHasSweep = postRowHasSweep;
            }
        }

        // Hardware Zero-Conflict Enforcement: guarantee that no single row on this SID chip
        // simultaneously triggers 2+ distinct FtPtrs (via 0x0A CmdSetFilterPtr and/or note-on FtPtr).
        if (totalRows > 0)
            EnforceChipZeroFilterConflictsInternal(chRows, totalRows, instruments, tables, chipChTuple, dryMap, chActiveEv, drySrBakeCache, secPerRow);

        // Ensure Row 0 has up to TWO free FX slots so 0x0A, 0x0F, and 0x0D can all fire on Row 0:
        if (totalRows > 0)
        {
            foreach (int cBake in new[] { c0, c2, c1 })
            {
                if (chipChArr.Count(c => chRows[c][0].Cmd == Gt2Constants.CmdNone) >= 2)
                    break;
                if (chRows[cBake][0].Cmd == Gt2Constants.CmdSetSr && chRows[cBake][0].Inst > 0)
                {
                    var usedSetB = new HashSet<int>();
                    foreach (var chX in chRows)
                        foreach (var rx in chX)
                            if (rx.Inst > 0) usedSetB.Add(rx.Inst);
                    if (usedSetB.Count < byte.MaxValue && instruments.Count < byte.MaxValue)
                    {
                        byte srArg = chRows[cBake][0].Data;
                        var srcIns = instruments[chRows[cBake][0].Inst - 1];
                        var cloneIns = srcIns.Clone();
                        cloneIns.Id = instruments.Count + 1;
                        cloneIns.Sr = srArg;
                        cloneIns.AutoVariantRule = null;
                        cloneIns.DualLayerInstId = 0;
                        cloneIns.ExtraLayers = null;
                        cloneIns.BakedFromInstId = srcIns.BakedFromInstId > 0 ? srcIns.BakedFromInstId : srcIns.Id;
                        instruments.Add(cloneIns);
                        chRows[cBake][0].Inst = (byte)cloneIns.Id;
                        chRows[cBake][0].Cmd = Gt2Constants.CmdNone;
                        chRows[cBake][0].Data = 0;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Guarantees across all SID chips that no row simultaneously triggers 2+ distinct filter pointers
    /// (via 0x0A CmdSetFilterPtr and/or note-on FtPtr).
    /// </summary>
    public static void EnforceAllChipsZeroFilterConflicts(
        TrackerRow[][] chRows,
        List<InstrumentDef> instruments,
        SongTables tables,
        int numSids,
        int? totalRows = null,
        IReadOnlyDictionary<int, DryTwinFallback>? dryTwinFallbacks = null)
    {
        if (chRows.Length == 0 || instruments.Count == 0)
            return;

        int effTotalRows = totalRows ?? chRows.Min(c => c.Length);
        if (effTotalRows <= 0)
            return;

        int effSids = Math.Clamp(numSids, 1, Math.Max(1, chRows.Length / 3));
        for (int chip = 0; chip < effSids; chip++)
        {
            var tuple = DualSid.ChipChannels(chip);
            if (tuple.Ch0 < chRows.Length)
                EnforceChipZeroFilterConflicts(chRows, effTotalRows, instruments, tables, tuple, dryTwinFallbacks);
        }
    }

    /// <summary>
    /// Guarantees on one SID chip that no row simultaneously triggers 2+ distinct filter pointers
    /// (via 0x0A CmdSetFilterPtr and/or note-on FtPtr).
    /// </summary>
    public static void EnforceChipZeroFilterConflicts(
        TrackerRow[][] chRows,
        int totalRows,
        List<InstrumentDef> instruments,
        SongTables tables,
        (int C0, int C1, int C2)? chipChTuple = null,
        IReadOnlyDictionary<int, DryTwinFallback>? dryTwinFallbacks = null)
    {
        if (totalRows <= 0 || chRows.Length == 0 || instruments.Count == 0)
            return;

        EnforceChipZeroFilterConflictsInternal(chRows, totalRows, instruments, tables, chipChTuple, dryTwinFallbacks);
    }

    private static void EnforceChipZeroFilterConflictsInternal(
        TrackerRow[][] chRows,
        int totalRows,
        List<InstrumentDef> instruments,
        SongTables tables,
        (int C0, int C1, int C2)? chipChTuple,
        IReadOnlyDictionary<int, DryTwinFallback>? dryMap,
        QuantizedEvent?[][]? chActiveEv = null,
        Dictionary<(int DryInstId, byte Ad, byte Sr), int>? sharedDrySrBakeCache = null,
        double secPerRow = 0.08)
    {
        var (c0, c1, c2) = chipChTuple ?? (0, 1, 2);
        int[] chipChArr = [c0, c1, c2];
        int effRows = totalRows;
        for (int lc = 0; lc < 3; lc++)
        {
            if (chipChArr[lc] >= chRows.Length)
                return;
            effRows = Math.Min(effRows, chRows[chipChArr[lc]].Length);
        }
        if (effRows <= 0)
            return;

        var instById = new Dictionary<int, InstrumentDef>(instruments.Count);
        int maxInstId = 0;
        foreach (var ins in instruments)
        {
            instById[ins.Id] = ins;
            if (ins.Id > maxInstId)
                maxInstId = ins.Id;
        }

        InstrumentDef? FindInst(int id) =>
            id > 0 && instById.TryGetValue(id, out var found) ? found : null;

        var sectionManagedCloneCache = new Dictionary<int, int>();
        var drySrBakeCache = sharedDrySrBakeCache ?? new Dictionary<(int DryInstId, byte Ad, byte Sr), int>();

        bool IsSafeToClearFtPtr(int instId, int excludeRow, int excludeCh)
        {
            int totalCh = chRows.Length;
            var scanInst = new int[totalCh];
            for (int sr = 0; sr < effRows; sr++)
            {
                for (int sc = 0; sc < totalCh; sc++)
                {
                    if (sr >= chRows[sc].Length)
                        continue;
                    var scCell = chRows[sc][sr];
                    if (scCell.Inst > 0 && FindInst(scCell.Inst) is not null)
                        scanInst[sc] = scCell.Inst;
                    int eff = scanInst[sc];
                    if (eff != instId)
                        continue;
                    if (sr == excludeRow && sc == excludeCh)
                        continue;
                    if (scCell.Note < Gt2Constants.NoteMin || scCell.Note > Gt2Constants.NoteMax)
                        continue;
                    if (scCell.Cmd == Gt2Constants.CmdTonePorta || scCell.Cmd == Gt2Constants.CmdSetFilterPtr)
                        continue;

                    // Check if a higher voice on this chip already overrides with 0x0A on row sr.
                    int chipBase = (sc / 3) * 3;
                    bool overriddenOnChipRow = false;
                    for (int vc = sc + 1; vc < Math.Min(totalCh, chipBase + 3); vc++)
                    {
                        if (sr < chRows[vc].Length && chRows[vc][sr].Cmd == Gt2Constants.CmdSetFilterPtr && chRows[vc][sr].Data > 0)
                        {
                            overriddenOnChipRow = true;
                            break;
                        }
                    }
                    if (!overriddenOnChipRow)
                        return false;
                }
            }
            return true;
        }

        var (subLayerIds, drumSubLayerIds) = CollectSubLayerSets(instruments);
        bool IsDrumSubCompanion(int instId) =>
            drumSubLayerIds.Contains(instId) && FindInst(instId) is { IsPercussion: true };

        // Count ACTUALLY USED instrument IDs across tracker rows (ignoring unused 1..71 classic slots
        // that TablePruner removes), so the 63-slot ceiling reflects real post-pruner instrument count.
        var activeUsedInstIds = new HashSet<int>();
        for (int sc = 0; sc < chRows.Length; sc++)
        {
            var rowsCh = chRows[sc];
            for (int sr = 0; sr < Math.Min(totalRows, rowsCh.Length); sr++)
            {
                if (rowsCh[sr].Inst > 0)
                    activeUsedInstIds.Add(rowsCh[sr].Inst);
            }
        }

        int GetOrCreateSectionManagedClone(int origInstId, int rowCtx, int chCtx)
        {
            if (sectionManagedCloneCache.TryGetValue(origInstId, out int cached))
                return cached;
            var origDef = FindInst(origInstId);
            if (origDef is null)
                return origInstId;

            if (activeUsedInstIds.Count >= byte.MaxValue || maxInstId >= byte.MaxValue)
            {
                if (dryMap is not null
                    && dryMap.TryGetValue(origInstId, out var fbDry)
                    && FindInst(fbDry.DryInstId) is { FtPtr: 0 })
                {
                    sectionManagedCloneCache[origInstId] = fbDry.DryInstId;
                    return fbDry.DryInstId;
                }
                if (IsSafeToClearFtPtr(origInstId, rowCtx, chCtx))
                {
                    origDef.FtPtr = 0;
                    origDef.IsPerNoteFilter = false;
                    sectionManagedCloneCache[origInstId] = origInstId;
                    return origInstId;
                }
                // Never match BaseProg == null with null (preventing SidFont/autotuned drums from falling back to
                // Id=1 'Holzfloete' or arbitrary BaseProg==null instruments in either allowClassicFallback mode),
                // and never match melodic <-> percussion or sub-layers/chords/ringmod modulators.
                bool origIsPerc = origDef.IsPercussion;
                int matchDryId = 0;
                if (origIsPerc && !string.IsNullOrEmpty(origDef.SidFontEntryId))
                {
                    for (int di = 0; di < instruments.Count; di++)
                    {
                        var cand = instruments[di];
                        if (cand.Id == origInstId
                            || cand.FtPtr != 0
                            || cand.IsPerNoteFilter
                            || !cand.IsAutotunedPerc
                            || !string.Equals(cand.SidFontEntryId, origDef.SidFontEntryId, StringComparison.Ordinal)
                            || cand.IsChord
                            || cand.IsRingmodModulator
                            || subLayerIds.Contains(cand.Id))
                            continue;
                        matchDryId = cand.Id;
                        break;
                    }
                }
                else if (!origIsPerc && origDef.BaseProg.HasValue)
                {
                    // Prefer exact SidFontCellKey match first, then closest compatible envelope
                    // (rejecting sustain-regime swaps such as sustained BaseS>=6 -> pluck BaseS<=2).
                    int bestScore = int.MaxValue;
                    for (int di = 0; di < instruments.Count; di++)
                    {
                        var cand = instruments[di];
                        if (cand.Id == origInstId
                            || cand.FtPtr != 0
                            || cand.IsPerNoteFilter
                            || !cand.BaseProg.HasValue
                            || cand.BaseProg.Value != origDef.BaseProg.Value
                            || cand.IsPercussion
                            || cand.IsChord
                            || cand.IsRingmodModulator
                            || subLayerIds.Contains(cand.Id))
                            continue;
                        bool sameCell = !string.IsNullOrEmpty(origDef.SidFontCellKey)
                            && string.Equals(cand.SidFontCellKey, origDef.SidFontCellKey, StringComparison.OrdinalIgnoreCase);
                        if (!sameCell && ((origDef.BaseS >= 6 && cand.BaseS <= 2) || (origDef.BaseS <= 2 && cand.BaseS >= 6)))
                            continue;
                        int candA = (cand.Ad >> 4) & 0x0F;
                        int candD = cand.Ad & 0x0F;
                        int origA = (origDef.Ad >> 4) & 0x0F;
                        int origD = origDef.Ad & 0x0F;
                        int envDist = Math.Abs(cand.BaseS - origDef.BaseS) * 3
                            + Math.Abs(candD - origD) * 2
                            + Math.Abs(candA - origA);
                        int score = sameCell ? envDist : 100 + envDist;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            matchDryId = cand.Id;
                        }
                    }
                }
                if (matchDryId > 0)
                {
                    sectionManagedCloneCache[origInstId] = matchDryId;
                    activeUsedInstIds.Add(matchDryId);
                    return matchDryId;
                }
                origDef.FtPtr = 0;
                origDef.IsPerNoteFilter = false;
                sectionManagedCloneCache[origInstId] = origInstId;
                return origInstId;
            }

            var clone = origDef.Clone();
            clone.Id = ++maxInstId;
            clone.FtPtr = 0;
            clone.IsPerNoteFilter = false;
            clone.AutoVariantRule = null;
            clone.DualLayerInstId = 0;
            clone.ExtraLayers = null;
            clone.BakedFromInstId = origDef.BakedFromInstId > 0 ? origDef.BakedFromInstId : origDef.Id;
            instruments.Add(clone);
            instById[clone.Id] = clone;
            activeUsedInstIds.Add(clone.Id);
            sectionManagedCloneCache[origInstId] = clone.Id;
            return clone.Id;
        }

        var activeInst = new int[3];
        var activeSustaining = new bool[3];
        var voiceSwappedDry = new bool[3];
        var swappedDryInstIds = new HashSet<int>();
        var noteOnPtrs = new List<(int Lc, int Channel, int Ptr, int EffInst)>(3);
        var cmdPtrs = new List<(int Lc, int Channel, int Ptr)>(3);

        void ScanRowFilterTriggers(int r, bool updateActiveInst)
        {
            noteOnPtrs.Clear();
            cmdPtrs.Clear();
            for (int lc = 0; lc < 3; lc++)
            {
                int ch = chipChArr[lc];
                var cell = chRows[ch][r];
                if (updateActiveInst)
                {
                    if (cell.Inst > 0)
                    {
                        activeInst[lc] = cell.Inst;
                        voiceSwappedDry[lc] = swappedDryInstIds.Contains(cell.Inst);
                    }
                    if (cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                        activeSustaining[lc] = activeInst[lc] > 0;
                    else if (cell.Note == Gt2Constants.NoteKeyOff)
                        activeSustaining[lc] = false;
                    else if (cell.Note == Gt2Constants.NoteKeyOn && activeInst[lc] > 0)
                        activeSustaining[lc] = true;
                }
                int effInst = activeInst[lc];

                if (cell.Cmd == Gt2Constants.CmdSetFilterPtr && cell.Data > 0)
                {
                    cmdPtrs.Add((lc, ch, cell.Data));
                }
                else if (effInst > 0
                         && cell.Note >= Gt2Constants.NoteMin && cell.Note <= Gt2Constants.NoteMax
                         && cell.Cmd != Gt2Constants.CmdTonePorta
                         && FindInst(effInst) is { FtPtr: > 0 } ins)
                {
                    // Keep drum sub-layers in hardware tick-0 trigger scan so their real FtPtr
                    // cannot silently hijack $D415-$D418 from a primary or sustaining voice.
                    noteOnPtrs.Add((lc, ch, ins.FtPtr, effInst));
                }
            }
        }

        for (int r = 0; r < effRows; r++)
        {
            ScanRowFilterTriggers(r, updateActiveInst: true);

            // 0. Strip orphan 0x0A commands whose target mask points exclusively to voices
            //    that were swapped to a DryTwin (FtPtr == 0) on an earlier row.
            int swappedDryMask = (voiceSwappedDry[0] ? 1 : 0) | (voiceSwappedDry[1] ? 2 : 0) | (voiceSwappedDry[2] ? 4 : 0);
            if (swappedDryMask != 0 && cmdPtrs.Count > 0)
            {
                bool clearedOrphanCmd = false;
                for (int i = 0; i < cmdPtrs.Count; i++)
                {
                    var cmdInfo = ParseFtProgFromTables(tables.FtL, tables.FtR, cmdPtrs[i].Ptr, tables.FtJumpTargets);
                    int mask = cmdInfo is not null ? (cmdInfo.ResMask & 0x07) : 0;
                    if (mask != 0 && (mask & ~swappedDryMask) == 0)
                    {
                        chRows[cmdPtrs[i].Channel][r].Cmd = Gt2Constants.CmdNone;
                        chRows[cmdPtrs[i].Channel][r].Data = 0;
                        clearedOrphanCmd = true;
                    }
                }
                if (clearedOrphanCmd)
                    ScanRowFilterTriggers(r, updateActiveInst: false);
            }

            // 1. Resolve multiple distinct 0x0A commands on the same chip row (keep the highest-channel command).
            if (cmdPtrs.Count >= 2)
            {
                int winCmdPtr = cmdPtrs[^1].Ptr;
                bool clearedAnyCmd = false;
                for (int i = 0; i < cmdPtrs.Count - 1; i++)
                {
                    if (cmdPtrs[i].Ptr != winCmdPtr)
                    {
                        chRows[cmdPtrs[i].Channel][r].Cmd = Gt2Constants.CmdNone;
                        chRows[cmdPtrs[i].Channel][r].Data = 0;
                        clearedAnyCmd = true;
                    }
                }
                if (clearedAnyCmd)
                    ScanRowFilterTriggers(r, updateActiveInst: false);
            }

            // 2. Determine winning chip filter pointer for this row.
            //    In GT2 c0->c1->c2 tick-0 order, a single 0x0A on a channel >= all note-on filter channels
            //    is an intentional masked filter override (used by SolveFilterTimelineViterbi);
            //    a conflict exists whenever 2+ note-ons trigger different FtPtrs OR a higher-channel note-on
            //    would overwrite a lower-channel 0x0A command.
            int cmdMaxLc = cmdPtrs.Count > 0 ? cmdPtrs[^1].Lc : -1;
            int cmdWinFp = cmdPtrs.Count > 0 ? cmdPtrs[^1].Ptr : 0;

            bool multiNoteConflict = false;
            if (noteOnPtrs.Count >= 2)
            {
                int firstNoteFp = noteOnPtrs[0].Ptr;
                for (int i = 1; i < noteOnPtrs.Count; i++)
                {
                    if (noteOnPtrs[i].Ptr != firstNoteFp)
                    {
                        multiNoteConflict = true;
                        break;
                    }
                }
            }

            bool noteOverwritesCmd = cmdWinFp > 0 && noteOnPtrs.Any(n => n.Lc > cmdMaxLc && n.Ptr != cmdWinFp);
            int sustainingMelFp = 0;
            if (cmdWinFp == 0 && noteOnPtrs.Count == 1)
            {
                var cand = noteOnPtrs[0];
                bool candIsSub = IsDrumSubCompanion(cand.EffInst);
                bool candIsPerc = candIsSub
                    || (FindInst(cand.EffInst) is { IsPercussion: true })
                    || (chActiveEv is not null && cand.Channel < chActiveEv.Length && r < chActiveEv[cand.Channel].Length && chActiveEv[cand.Channel][r]?.IsDrum == true);
                bool candHasDryTwin = dryMap is not null
                    && (dryMap.ContainsKey(cand.EffInst)
                        || (FindInst(cand.EffInst) is { BakedFromInstId: > 0 } cDef && dryMap.ContainsKey(cDef.BakedFromInstId)));
                var candFtInfo = (!candIsPerc && candHasDryTwin)
                    ? ParseFtProgFromTables(tables.FtL, tables.FtR, cand.Ptr, tables.FtJumpTargets)
                    : null;

                for (int ol = 0; ol < 3; ol++)
                {
                    if (ol == cand.Lc || !activeSustaining[ol])
                        continue;
                    int oInst = activeInst[ol];
                    if (oInst <= 0 || IsDrumSubCompanion(oInst) || FindInst(oInst) is not { FtPtr: > 0 } oIns || oIns.FtPtr == cand.Ptr)
                        continue;

                    if (candIsPerc)
                    {
                        sustainingMelFp = oIns.FtPtr;
                        break;
                    }
                    if (!oIns.IsPercussion && candHasDryTwin && candFtInfo is not null)
                    {
                        var oFtInfo = ParseFtProgFromTables(tables.FtL, tables.FtR, oIns.FtPtr, tables.FtJumpTargets);
                        if (oFtInfo is not null && (oFtInfo.Mode != candFtInfo.Mode || Math.Abs(oFtInfo.Cutoff - candFtInfo.Cutoff) > 16))
                        {
                            sustainingMelFp = oIns.FtPtr;
                            break;
                        }
                    }
                }
            }
            if (!multiNoteConflict && !noteOverwritesCmd && sustainingMelFp == 0)
                continue;

            int winFp;
            if (cmdWinFp > 0)
            {
                winFp = cmdWinFp;
            }
            else if (sustainingMelFp > 0)
            {
                winFp = sustainingMelFp;
            }
            else
            {
                // Prefer a primary/melodic note-on over a secondary drum companion when choosing chip filter owner.
                int prefIdx = noteOnPtrs.FindIndex(n => !IsDrumSubCompanion(n.EffInst));
                winFp = prefIdx >= 0 ? noteOnPtrs[prefIdx].Ptr : noteOnPtrs[0].Ptr;
            }
            var winInfo = ParseFtProgFromTables(tables.FtL, tables.FtR, winFp, tables.FtJumpTargets);
            int winMask = winInfo is not null ? (winInfo.ResMask & 0x07) : 0x07;

            // Keep the first matching note-on voice (or none if 0x0A or a sustaining melodic voice owns it)
            // and neutralize conflicting note-on FtPtrs so tick-0 hardware cannot hijack $D415-$D418.
            bool keptOwner = cmdWinFp > 0 || sustainingMelFp > 0;
            foreach (var (lc, ch, insFp, effInst) in noteOnPtrs)
            {
                if (!keptOwner && insFp == winFp)
                {
                    keptOwner = true;
                    continue;
                }
                if (insFp == winFp && !noteOverwritesCmd)
                    continue;
                if (cmdWinFp > 0 && lc < cmdMaxLc && !multiNoteConflict)
                    continue;

                bool voiceInWinMask = (winMask & (1 << lc)) != 0;
                int newInstId;
                DryTwinFallback fb = default;
                bool hasDryTwin = !voiceInWinMask
                    && dryMap is not null
                    && (dryMap.TryGetValue(effInst, out fb)
                        || (FindInst(effInst) is { BakedFromInstId: > 0 } effDef && dryMap.TryGetValue(effDef.BakedFromInstId, out fb)))
                    && FindInst(fb.DryInstId) is { FtPtr: 0 };
                bool fellBackToDry = hasDryTwin;
                if (hasDryTwin)
                {
                    chRows[ch][r].Inst = (byte)fb.DryInstId;
                    var oldDef = FindInst(effInst);
                    var dryDef = FindInst(fb.DryInstId);
                    if (oldDef is not null && dryDef is not null)
                    {
                        var ev3398 = chActiveEv is not null && ch < chActiveEv.Length && r < chActiveEv[ch].Length
                            ? chActiveEv[ch][r]
                            : null;
                        double? evDyn = ev3398?.Dyn;
                        double? evDurSec = ev3398 is not null ? Math.Max(1, ev3398.R1 - r) * secPerRow : null;
                        RescaleCmdSetSrForDryTwin(
                            ref chRows[ch][r],
                            oldDef,
                            dryDef,
                            instruments,
                            drySrBakeCache,
                            findInst: FindInst,
                            allocateCloneId: _ => (activeUsedInstIds.Count >= byte.MaxValue || maxInstId >= byte.MaxValue) ? byte.MaxValue + 1 : maxInstId + 1,
                            onCloneCreated: c => { maxInstId = Math.Max(maxInstId, c.Id); instById[c.Id] = c; },
                            evDyn: evDyn,
                            evDurSec: evDurSec);
                    }
                    newInstId = chRows[ch][r].Inst;
                    if (oldDef is not null)
                        ClearOrphanSubLayerNotes(chRows, chActiveEv, totalRows, ch, r, oldDef, instruments);
                }
                else
                {
                    newInstId = GetOrCreateSectionManagedClone(effInst, r, ch);
                    fellBackToDry = dryMap is not null
                        && FindInst(effInst) is { FtPtr: > 0 }
                        && FindInst(newInstId) is { FtPtr: 0 }
                        && newInstId != effInst
                        && dryMap.TryGetValue(effInst, out var fbCheck)
                        && fbCheck.DryInstId == newInstId;
                }
                chRows[ch][r].Inst = (byte)newInstId;
                activeUsedInstIds.Add(newInstId);
                activeInst[lc] = newInstId;
                if (fellBackToDry)
                {
                    voiceSwappedDry[lc] = true;
                    swappedDryInstIds.Add(newInstId);
                }
            }
        }
    }
}
