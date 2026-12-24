namespace ChipForge.Core;

/// <summary>
/// Unused instrument &amp; table pruning, exact deduplication, suffix-sharing,
/// 255-row budget enforcement, and MOS 6581/8580 LFSR-safe gatetimer tightening.
/// </summary>
public static class TablePruner
{
    private sealed class TableSegKey : IEquatable<TableSegKey>, IComparable<TableSegKey>
    {
        public readonly (byte L, byte R)[] Rows;
        private readonly int _hash;

        public TableSegKey((byte L, byte R)[] rows)
        {
            Rows = rows;
            var hc = new HashCode();
            for (int i = 0; i < rows.Length; i++)
            {
                hc.Add(rows[i].L);
                hc.Add(rows[i].R);
            }
            _hash = hc.ToHashCode();
        }

        public int Length => Rows.Length;

        public bool Equals(TableSegKey? other)
        {
            if (other is null || Rows.Length != other.Rows.Length || _hash != other._hash)
                return false;
            for (int i = 0; i < Rows.Length; i++)
            {
                if (Rows[i] != other.Rows[i])
                    return false;
            }
            return true;
        }

        public int CompareTo(TableSegKey? other)
        {
            if (other is null)
                return 1;
            int minLen = Math.Min(Rows.Length, other.Rows.Length);
            for (int i = 0; i < minLen; i++)
            {
                int cmpL = Rows[i].L.CompareTo(other.Rows[i].L);
                if (cmpL != 0)
                    return cmpL;
                int cmpR = Rows[i].R.CompareTo(other.Rows[i].R);
                if (cmpR != 0)
                    return cmpR;
            }
            return Rows.Length.CompareTo(other.Rows.Length);
        }

        public override bool Equals(object? obj) => obj is TableSegKey other && Equals(other);
        public override int GetHashCode() => _hash;
    }

    /// <summary>
    /// Returns true iff MOS 6581/8580 15-bit ADSR rate-counter LFSR cannot wrap around
    /// (32,767 clocks = 33.26 ms) across Gate 1-&gt;0 (D-&gt;R) and Gate 0-&gt;1 (R-&gt;A) transitions:
    /// requires monotonically non-decreasing rate periods (D &lt;= R &lt;= A).
    /// </summary>
    public static bool IsNohrLfsrSafe(byte ad, byte sr)
    {
        int a = (ad >> 4) & 0x0F;
        int d = ad & 0x0F;
        int r = sr & 0x0F;
        return d <= r && r <= a;
    }

    /// <summary>
    /// Derives hardware-exact GT2 Hard-Restart (gt_hr) and No-HR (gt_nohr) gate timers
    /// directly from MOS 6581/8580 silicon physics.
    /// </summary>
    public static (int GtHr, int GtNohr) ComputePhysicalGatetimers(int multispeed = 1, bool isNtsc = false)
    {
        int ms = Math.Max(0, multispeed);
        double baseFps = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double fps = baseFps * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int gtHr = Math.Max(2, Math.Min(0x3F, (int)Math.Ceiling(0.034 * fps)));
        int gtNohr = 0x80 | Math.Min(0x0F, gtHr);
        return (gtHr, gtNohr);
    }

    public static (List<InstrumentDef> Instruments, List<List<TrackerRow>> Patterns, SongTables Tables)
        PruneUnusedInstrumentsAndTables(
            IReadOnlyList<InstrumentDef> instruments,
            List<List<TrackerRow>> patterns,
            SongTables tables,
            int multispeed = 1,
            IReadOnlySet<int>? manualInstrumentIds = null,
            bool isNtsc = false,
            bool scaleClassicWt = true,
            IReadOnlyList<byte[]>? orderLists = null)
    {
        var instById = new Dictionary<int, InstrumentDef>(instruments.Count);
        foreach (var i in instruments)
            instById[i.Id] = i;

        var usedInstSet = new SortedSet<int>();
        foreach (var pat in patterns)
        {
            foreach (TrackerRow r in pat)
            {
                if (r.Inst > 0 && instById.ContainsKey(r.Inst))
                    usedInstSet.Add(r.Inst);
            }
        }

        bool needsDefaultInst1 = false;
        if (orderLists is { Count: > 0 })
        {
            foreach (byte[] ord in orderLists)
            {
                int curInst = 0;
                for (int oi = 0; oi < ord.Length; oi++)
                {
                    byte b = ord[oi];
                    if (b == 0xFF)
                        break;
                    if (b >= 0xD0 || b >= patterns.Count)
                        continue; // skip repeat (0xD0..0xDF) and transpose (0xE0..0xFE)
                    foreach (TrackerRow r in patterns[b])
                    {
                        if (r.Inst > 0)
                        {
                            curInst = r.Inst;
                            break;
                        }
                        if (r.Note is >= 0x60 and <= 0xBC && curInst == 0)
                        {
                            needsDefaultInst1 = true;
                            break;
                        }
                    }
                    if (needsDefaultInst1 || curInst > 0)
                        break;
                }
                if (needsDefaultInst1)
                    break;
            }
        }
        else
        {
            foreach (var pat in patterns)
            {
                foreach (TrackerRow r in pat)
                {
                    if (r.Inst > 0)
                        break;
                    if (r.Note is >= 0x60 and <= 0xBC && r.Inst == 0)
                    {
                        needsDefaultInst1 = true;
                        break;
                    }
                }
                if (needsDefaultInst1)
                    break;
            }
        }

        if ((usedInstSet.Count == 0 || needsDefaultInst1) && instById.Count > 0)
        {
            if (instById.ContainsKey(1))
                usedInstSet.Add(1);
            else if (usedInstSet.Count == 0)
                usedInstSet.Add(instById.Keys.Min());
        }

        // Preserve manual sub-layers referenced transitively by any used instrument
        // (DualLayerInstId / DrumLayerInstId / ExtraLayers). Unreferenced auto-generated sub-layers
        // absent from patterns and manualInstrumentIds remain prunable to save GT2 instrument slots.
        if (usedInstSet.Count > 0 && manualInstrumentIds is { Count: > 0 })
        {
            var layerQueue = new Queue<int>(usedInstSet);
            while (layerQueue.Count > 0)
            {
                if (!instById.TryGetValue(layerQueue.Dequeue(), out var parent))
                    continue;
                if (parent.DrumLayerInstId > 0 && manualInstrumentIds.Contains(parent.DrumLayerInstId) && instById.ContainsKey(parent.DrumLayerInstId) && usedInstSet.Add(parent.DrumLayerInstId))
                    layerQueue.Enqueue(parent.DrumLayerInstId);
                if (parent.DualLayerInstId > 0 && manualInstrumentIds.Contains(parent.DualLayerInstId) && instById.ContainsKey(parent.DualLayerInstId) && usedInstSet.Add(parent.DualLayerInstId))
                    layerQueue.Enqueue(parent.DualLayerInstId);
                if (parent.ExtraLayers is { Count: > 0 } extras)
                {
                    foreach (var ex in extras)
                    {
                        if (ex.InstId > 0 && manualInstrumentIds.Contains(ex.InstId) && instById.ContainsKey(ex.InstId) && usedInstSet.Add(ex.InstId))
                            layerQueue.Enqueue(ex.InstId);
                    }
                }
            }
        }

        List<int> usedInstIds = [.. usedInstSet];

        IReadOnlyList<byte> wtL = tables.WtL;
        IReadOnlyList<byte> wtR = tables.WtR;
        IReadOnlyList<byte> ptL = tables.PtL;
        IReadOnlyList<byte> ptR = tables.PtR;
        IReadOnlyList<byte> ftL = tables.FtL;
        IReadOnlyList<byte> ftR = tables.FtR;
        IReadOnlyList<byte> stL = tables.StL;
        IReadOnlyList<byte> stR = tables.StR;

        var instCounts = new Dictionary<int, int>();
        foreach (var pat in patterns)
        {
            foreach (TrackerRow r in pat)
            {
                if (r.Inst > 0)
                    instCounts[r.Inst] = instCounts.GetValueOrDefault(r.Inst) + 1;
            }
        }

        byte PrimaryWave(InstrumentDef insD)
        {
            int wp = insD.WtPtr;
            byte wLast = (byte)(insD.FirstWave & 0xF0);
            int idxW = wp;
            var seenW = new HashSet<int>();
            while (idxW >= 1 && idxW <= wtL.Count && seenW.Add(idxW) && seenW.Count <= 12)
            {
                byte lwV = wtL[idxW - 1];
                if (lwV == 0xFF)
                    break;
                if (lwV is >= 0x10 and < 0xF0)
                    wLast = (byte)(lwV & 0xF0);
                idxW++;
            }
            return wLast;
        }

        // Lossless exact-hardware deduplication: collapse used instruments with identical
        // register/table/routing behavior even when <= 63 so GT2 slots are never wasted.
        bool HasIdenticalHardwareCore(InstrumentDef ia, InstrumentDef ib, bool compareSr) =>
            ia.Ad == ib.Ad
            && (!compareSr || ia.Sr == ib.Sr)
            && ia.WtPtr == ib.WtPtr
            && ia.PtPtr == ib.PtPtr
            && ia.FtPtr == ib.FtPtr
            && ia.StPtr == ib.StPtr
            && ia.VibDelay == ib.VibDelay
            && ia.GateTimer == ib.GateTimer
            && ia.FirstWave == ib.FirstWave
            && ia.MaxWtRel == ib.MaxWtRel
            && ia.IsChord == ib.IsChord
            && ia.IsRingmodModulator == ib.IsRingmodModulator
            && ia.IsRingmodCarrier == ib.IsRingmodCarrier
            && ia.IsPerNoteFilter == ib.IsPerNoteFilter
            && ia.IsAutotunedMelodic == ib.IsAutotunedMelodic
            && ia.IsAutotunedPerc == ib.IsAutotunedPerc
            && ia.IsPercussionTransient == ib.IsPercussionTransient
            && ia.IsUnpitchedPerc == ib.IsUnpitchedPerc
            && ia.IsNonTransposable == ib.IsNonTransposable
            && ia.IsWtScaled == ib.IsWtScaled
            && ia.IsExplicitlyDryLayer == ib.IsExplicitlyDryLayer
            && (!compareSr || ia.IsMelodicClone == ib.IsMelodicClone)
            && ia.IsSongLocalCombo == ib.IsSongLocalCombo
            && ia.BaseProg == ib.BaseProg
            && ia.DrumLayerInstId == ib.DrumLayerInstId
            && ia.DualLayerInstId == ib.DualLayerInstId
            && ia.PrimaryLayerVol == ib.PrimaryLayerVol
            && string.Equals(ia.SidFontTierKind, ib.SidFontTierKind, StringComparison.Ordinal)
            && ia.AutoVariantRule == ib.AutoVariantRule
            && ia.AutotuneRmVariant == ib.AutotuneRmVariant
            && (!compareSr
                || ReferenceEquals(ia.LufsProfile, ib.LufsProfile)
                || (ia.LufsProfile is not null && ib.LufsProfile is not null
                    && ia.LufsProfile.AvgSustainLufs.Equals(ib.LufsProfile.AvgSustainLufs)))
            && (ia.ExtraLayers?.Count ?? 0) == (ib.ExtraLayers?.Count ?? 0)
            && (ia.ExtraLayers is null || ib.ExtraLayers is null
                || ia.ExtraLayers.Zip(ib.ExtraLayers).All(pair => pair.First == pair.Second));

        bool HasIdenticalHardware(InstrumentDef ia, InstrumentDef ib) =>
            HasIdenticalHardwareCore(ia, ib, compareSr: true);

        bool HasIdenticalHardwareExceptSr(InstrumentDef ia, InstrumentDef ib) =>
            HasIdenticalHardwareCore(ia, ib, compareSr: false);

        // Checks whether collapsing two instruments that differ only in Sr preserves MOS 6581/8580
        // NoHR / LFSR-wraparound GateTimer & FirstWave behavior (which GT2 evaluates on the header
        // before tick 0 independently of CmdSetSr).
        bool AreSrHeadersMergeCompatible(InstrumentDef ia, InstrumentDef ib, bool isManual)
        {
            if (isManual)
                return true;
            if ((ia.GateTimer & 0x80) == 0 && (ib.GateTimer & 0x80) == 0)
                return true;
            if ((ia.GateTimer & 0x80) != (ib.GateTimer & 0x80))
                return false;
            int aN = (ia.Ad >> 4) & 0x0F;
            int rA = ia.Sr & 0x0F;
            int rB = ib.Sr & 0x0F;
            return (aN < rA) == (aN < rB)
                && IsNohrLfsrSafe(ia.Ad, ia.Sr) == IsNohrLfsrSafe(ib.Ad, ib.Sr);
        }

        (bool Ok, byte Mode, int Cutoff, byte Res, byte Mask) TryReadStaticFilter(IReadOnlyList<byte> fl, IReadOnlyList<byte> fr, int fp)
        {
            if (fp < 1 || fp > fl.Count)
                return (false, 0, -1, 0, 0);
            byte hdr = fl[fp - 1];
            if (hdr < 0x80 || hdr == Gt2Constants.TableEndJump)
                return (false, 0, -1, 0, 0);
            byte mode = (byte)(hdr & 0x70);
            byte res = (byte)((fr[fp - 1] >> 4) & 0x0F);
            byte mask = (byte)(fr[fp - 1] & 0x07);
            int cutoff = -1;
            int idx = fp;
            int steps = 0;
            bool foundEnd = false;
            while (idx < fl.Count && steps++ < 16)
            {
                byte l = fl[idx];
                if (l == Gt2Constants.TableEndJump)
                {
                    int target = tables.GetFtJumpTarget(idx + 1);
                    if (target != 0 && (target < fp || target > idx))
                        return (false, 0, -1, 0, 0); // jumps outside static prefix (could enter a sweep)
                    foundEnd = true;
                    break;
                }
                if (l == 0x00)
                {
                    if (cutoff < 0)
                        cutoff = fr[idx];
                    else if (fr[idx] != cutoff)
                        return (false, 0, -1, 0, 0); // dynamic step
                }
                else
                {
                    return (false, 0, -1, 0, 0); // sweep or modulation
                }
                idx++;
            }
            return foundEnd && cutoff >= 0 ? (true, mode, cutoff, res, mask) : (false, (byte)0, -1, (byte)0, (byte)0);
        }

        double InstDist(int idA, int idB)
        {
            InstrumentDef ia = instById[idA];
            InstrumentDef ib = instById[idB];
            byte wa = PrimaryWave(ia);
            byte wb = PrimaryWave(ib);
            double d = wa == wb ? 0.0 : 12.0;
            if (ia.IsChord != ib.IsChord)
                d += 25.0;
            bool iaPerc = ia.IsPercussion;
            bool ibPerc = ib.IsPercussion;
            if (iaPerc != ibPerc)
                d += 35.0;
            if (ia.IsRingmodModulator != ib.IsRingmodModulator)
                d += 100.0;
            if (ia.IsRingmodCarrier != ib.IsRingmodCarrier)
                d += 50.0;
            if (ia.IsPerNoteFilter != ib.IsPerNoteFilter)
                d += 8.0;
            if (ia.FtPtr != ib.FtPtr)
            {
                var fa = TryReadStaticFilter(ftL, ftR, ia.FtPtr);
                var fb = TryReadStaticFilter(ftL, ftR, ib.FtPtr);
                if (fa.Ok && fb.Ok && fa.Mode == fb.Mode && fa.Mask == fb.Mask)
                {
                    double octDiff = Math.Abs(Math.Log2((fa.Cutoff + 1.0) / (fb.Cutoff + 1.0)));
                    d += octDiff * 12.0 + Math.Abs(fa.Res - fb.Res) * 3.0;
                }
                else
                {
                    d += 100.0;
                }
            }
            if ((ia.GateTimer & 0xC0) != (ib.GateTimer & 0xC0))
                d += 4.0;
            int aA = (ia.Ad >> 4) & 0xF;
            int aB = (ib.Ad >> 4) & 0xF;
            int dA = ia.Ad & 0xF;
            int dB = ib.Ad & 0xF;
            int sA = (ia.Sr >> 4) & 0xF;
            int sB = (ib.Sr >> 4) & 0xF;
            int rA = ia.Sr & 0xF;
            int rB = ib.Sr & 0xF;
            double decayWeight = (15 - Math.Min(sA, sB)) / 15.0;
            d += Math.Abs(Math.Log2(FilterMaskAndCoherencePrimitives.SidAttackSecTable[aA]
                / FilterMaskAndCoherencePrimitives.SidAttackSecTable[aB])) * 0.8;
            d += Math.Abs(Math.Log2(Stage3Fx.SidRelSecTable[dA] / Stage3Fx.SidRelSecTable[dB])) * 1.0 * decayWeight;
            int effSA = sA;
            int effSB = sB;
            if (ia.WtPtr != ib.WtPtr)
            {
                var (_, effSrA) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(ia, tables);
                var (_, effSrB) = FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(ib, tables);
                effSA = (effSrA >> 4) & 0xF;
                effSB = (effSrB >> 4) & 0xF;
            }
            double sustainDbDiff = Math.Abs(20.0 * Math.Log10((effSA + 0.5) / (effSB + 0.5)));
            d += sustainDbDiff * 2.5;
            d += Math.Abs(Math.Log2(Stage3Fx.SidRelSecTable[rA] / Stage3Fx.SidRelSecTable[rB])) * 0.5;
            if (ia.PtPtr != ib.PtPtr)
                d += 1.5;
            return d;
        }

        // Pass 1 (lossless): always collapse used instruments with identical hardware
        // register/table/routing behavior (even when <= 63) so GT2 slots are never wasted.
        var exactDedupMap = new Dictionary<int, int>();
        {
            var canonicalOrder = usedInstIds
                .OrderBy(x => (x == 1 && needsDefaultInst1) ? 0 : 1)
                .ThenBy(x => (manualInstrumentIds is not null && manualInstrumentIds.Contains(x)) ? 0 : 1)
                .ThenByDescending(x => instCounts.GetValueOrDefault(x))
                .ThenBy(x => x)
                .ToList();
            var keptCanon = new List<int>(canonicalOrder.Count);
            foreach (int id in canonicalOrder)
            {
                if (!instById.TryGetValue(id, out var curDef))
                {
                    keptCanon.Add(id);
                    continue;
                }
                bool curIsManual = manualInstrumentIds is not null && manualInstrumentIds.Contains(id);
                int dupTarget = 0;
                foreach (int existingId in keptCanon)
                {
                    bool exIsManual = manualInstrumentIds is not null && manualInstrumentIds.Contains(existingId);
                    if (instById.TryGetValue(existingId, out var exDef)
                        && existingId != id
                        && !(id == 1 && needsDefaultInst1)
                        && curIsManual == exIsManual
                        && HasIdenticalHardware(curDef, exDef))
                    {
                        dupTarget = existingId;
                        break;
                    }
                }
                if (dupTarget > 0)
                {
                    exactDedupMap[id] = dupTarget;
                    instCounts[dupTarget] = instCounts.GetValueOrDefault(dupTarget) + instCounts.GetValueOrDefault(id);
                }
                else
                {
                    keptCanon.Add(id);
                }
            }
            if (exactDedupMap.Count > 0)
            {
                int ResolveExact(int x)
                {
                    while (exactDedupMap.TryGetValue(x, out int nxt))
                        x = nxt;
                    return x;
                }
                var dedupPats = new List<List<TrackerRow>>(patterns.Count);
                foreach (var pat in patterns)
                {
                    var mp = new List<TrackerRow>(pat.Count);
                    foreach (TrackerRow r in pat)
                    {
                        TrackerRow nr = r;
                        nr.Inst = r.Inst > 0 ? (byte)ResolveExact(r.Inst) : (byte)0;
                        mp.Add(nr);
                    }
                    dedupPats.Add(mp);
                }
                patterns = dedupPats;
                keptCanon.Sort();
                usedInstIds = keptCanon;
            }
        }

        var srMergeMap = new Dictionary<int, int>();
        var mergeMap = new Dictionary<int, int>();

        int ResolveCurrentInst(int rawId)
        {
            int cur = rawId;
            while (exactDedupMap.TryGetValue(cur, out int next))
                cur = next;
            while (srMergeMap.TryGetValue(cur, out int next))
                cur = next;
            while (mergeMap.TryGetValue(cur, out int next))
                cur = next;
            return cur;
        }

        HashSet<int> CollectReferencedSubLayerIds(IEnumerable<int> ids)
        {
            var refs = new HashSet<int>();
            foreach (int id in ids)
            {
                if (!instById.TryGetValue(id, out var d))
                    continue;
                if (d.DrumLayerInstId > 0)
                    refs.Add(ResolveCurrentInst(d.DrumLayerInstId));
                if (d.DualLayerInstId > 0)
                    refs.Add(ResolveCurrentInst(d.DualLayerInstId));
                if (d.ExtraLayers is { Count: > 0 } extras)
                {
                    foreach (var ex in extras)
                    {
                        if (ex.InstId > 0)
                            refs.Add(ResolveCurrentInst(ex.InstId));
                    }
                }
            }
            return refs;
        }

        bool IsProtectedRoleInst(int id) =>
            instById.TryGetValue(id, out var d)
            && (d.IsRingmodModulator || d.IsRingmodCarrier || d.IsChord || d.IsSongLocalCombo);

        bool IsProtectedSpecialInst(int id, HashSet<int> subLayerIds) =>
            subLayerIds.Contains(id) || IsProtectedRoleInst(id);

        int GetFamilyId(int id) =>
            instById.TryGetValue(id, out var d) && d.BakedFromInstId > 0 ? d.BakedFromInstId : id;

        bool IsCloneInst(int id) =>
            instById.TryGetValue(id, out var d) && (d.BakedFromInstId > 0 || d.IsMelodicClone);

        Dictionary<int, int> BuildFamilyCounts(IEnumerable<int> activeIds)
        {
            var counts = new Dictionary<int, int>();
            foreach (int id in activeIds)
            {
                int fam = GetFamilyId(id);
                counts[fam] = counts.GetValueOrDefault(fam) + 1;
            }
            return counts;
        }

        bool HasDirectSubLayerRef(int parentId, int targetId)
        {
            if (!instById.TryGetValue(parentId, out var d))
                return false;
            int resolvedTarget = ResolveCurrentInst(targetId);
            if ((d.DrumLayerInstId > 0 && ResolveCurrentInst(d.DrumLayerInstId) == resolvedTarget)
                || (d.DualLayerInstId > 0 && ResolveCurrentInst(d.DualLayerInstId) == resolvedTarget))
            {
                return true;
            }
            if (d.ExtraLayers is { Count: > 0 } extras)
            {
                foreach (var ex in extras)
                {
                    if (ex.InstId > 0 && ResolveCurrentInst(ex.InstId) == resolvedTarget)
                        return true;
                }
            }
            return false;
        }

        var usedVoiceBitsByInst = new Dictionary<int, byte>();
        if (orderLists is not null)
        {
            for (int chIdx = 0; chIdx < orderLists.Count; chIdx++)
            {
                byte voiceBit = (byte)(1 << (chIdx % 3));
                var ord = orderLists[chIdx];
                int curInstId = 0;
                for (int oi = 0; oi < ord.Length; oi++)
                {
                    int pid = ord[oi];
                    if (pid == Gt2Constants.TableEndJump)
                        break;
                    if (pid >= 0xD0 || pid >= patterns.Count)
                        continue;
                    var pat = patterns[pid];
                    for (int ri = 0; ri < pat.Count; ri++)
                    {
                        var r = pat[ri];
                        if (r.Inst > 0)
                            curInstId = r.Inst;
                        if (r.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax && curInstId > 0)
                            usedVoiceBitsByInst[curInstId] = (byte)(usedVoiceBitsByInst.GetValueOrDefault(curInstId) | voiceBit);
                    }
                }
            }
        }

        (int Src, int Dst) PickMergePair(
            IReadOnlyList<int> candidates,
            IReadOnlyList<int> activeIds,
            HashSet<int> subLayerIds)
        {
            var candidateSet = candidates.Count == activeIds.Count ? null : candidates.ToHashSet();
            var famCounts = BuildFamilyCounts(activeIds);
            // Collapse redundant clones (filter-mask / SR / phrase clones of either drums or melodic
            // instruments) with at least one surviving sibling in the same family BEFORE ever
            // sacrificing unique melodic leads (e.g. Ocarina/Strings) or primary drum bases.
            int candSrc = candidates
                .OrderBy(x => (x == 1 && needsDefaultInst1) ? 2 : (IsCloneInst(x) && !subLayerIds.Contains(x) && famCounts.GetValueOrDefault(GetFamilyId(x)) >= 2 ? 0 : 1))
                .ThenBy(x => (instById.TryGetValue(x, out var candIns) && candIns.IsPercussion) ? 1 : 0)
                .ThenBy(x => IsProtectedSpecialInst(x, subLayerIds) ? 1 : 0)
                .ThenBy(x => instCounts.GetValueOrDefault(x))
                .First();

            int srcFam = GetFamilyId(candSrc);
            bool srcIsClone = IsCloneInst(candSrc);
            var famSiblings = srcIsClone
                ? activeIds.Where(y => y != candSrc && GetFamilyId(y) == srcFam).ToList()
                : [];
            var dstPool = famSiblings.Count > 0 ? famSiblings : activeIds.Where(y => y != candSrc).ToList();

            double SiblingDist(int idA, int idB)
            {
                if (famSiblings.Count == 0)
                    return InstDist(idA, idB);
                // Strictly disjoint, monotonic filter-preservation hierarchy (on top of InstDist):
                //   both static, same mode, same mask          (InstDist: 0..~35 typical)
                //   < both static, same mode, subset mask      ( 80..115; flipped below to keep narrow mask)
                //   < both static, same mode, disjoint/overlap (140..175)
                //   < both active, diff mode or dynamic        (200)
                //   < active <-> inactive (ft=00 / bypass)     (260)
                InstrumentDef ia = instById[idA];
                InstrumentDef ib = instById[idB];
                double d = InstDist(idA, idB);
                if (ia.FtPtr != ib.FtPtr)
                {
                    var fa = TryReadStaticFilter(ftL, ftR, ia.FtPtr);
                    var fb = TryReadStaticFilter(ftL, ftR, ib.FtPtr);
                    bool actA = FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, ia.FtPtr);
                    bool actB = FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, ib.FtPtr);
                    bool staticSameModeDiffMask = actA && actB && fa.Ok && fb.Ok && fa.Mode == fb.Mode && fa.Mask != fb.Mask;
                    bool staticSameModeSameMask = actA && actB && fa.Ok && fb.Ok && fa.Mode == fb.Mode && fa.Mask == fb.Mask;
                    if (staticSameModeDiffMask)
                    {
                        double octDiff = Math.Abs(Math.Log2((fa.Cutoff + 1.0) / (fb.Cutoff + 1.0)));
                        double cutResDist = Math.Min(35.0, octDiff * 12.0 + Math.Abs(fa.Res - fb.Res) * 3.0);
                        bool isSubsetPair = fa.Mask != 0 && fb.Mask != 0
                            && ((fa.Mask & fb.Mask) == fa.Mask || (fa.Mask & fb.Mask) == fb.Mask);
                        byte srcBits = usedVoiceBitsByInst.GetValueOrDefault(idA);
                        bool dstDropsSrcVoice = (srcBits & ~fb.Mask) != 0;
                        d -= 100.0;
                        // Keep static same-mode mask merges strictly below +200 (diff mode / dynamic filter):
                        // max = 35 + 120 + 25 = 180 < 200.
                        d += cutResDist + (isSubsetPair ? 75.0 : 120.0) + (dstDropsSrcVoice ? 25.0 : 0.0);
                    }
                    else if (!staticSameModeSameMask)
                    {
                        // InstDist already added +100.0 for all non-matching filters.
                        if (actA && actB)
                            d += 100.0; // total +200.0: diff mode or dynamic filter
                        else if (actA != actB)
                            d += 160.0; // total +260.0: active <-> unfiltered/bypass
                        else
                            d -= 100.0; // both inactive (ft=00 vs bypass header)
                    }
                }
                return d;
            }

            int bestDst = dstPool
                .OrderBy(y => SiblingDist(candSrc, y))
                .First();

            // Preserve (1) a narrower static $D417 filter mask (e.g. 0x04 over 0x07) so a filtered
            // drum never hijacks adjacent melodic voices, and (2) for hardware-identical clones of
            // the same family (e.g. tempo-baked siblings), whichever decay lies closer in
            // logarithmic SID time to the un-trimmed family base instrument (when its decay is active).
            if (famSiblings.Count > 0
                && instById.TryGetValue(candSrc, out var srcIns)
                && instById.TryGetValue(bestDst, out var dstIns)
                && (candidateSet is null || candidateSet.Contains(bestDst))
                && !HasDirectSubLayerRef(candSrc, bestDst)
                && !(bestDst == 1 && needsDefaultInst1)
                && !IsProtectedSpecialInst(bestDst, subLayerIds)
                && !(manualInstrumentIds is not null
                    && manualInstrumentIds.Contains(bestDst)
                    && !manualInstrumentIds.Contains(candSrc)))
            {
                if (srcIns.FtPtr != dstIns.FtPtr)
                {
                    var fa = TryReadStaticFilter(ftL, ftR, srcIns.FtPtr);
                    var fb = TryReadStaticFilter(ftL, ftR, dstIns.FtPtr);
                    if (fa.Ok && fb.Ok && fa.Mode == fb.Mode && fa.Mask != 0 && fa.Mask != fb.Mask)
                    {
                        byte srcBits = usedVoiceBitsByInst.GetValueOrDefault(candSrc);
                        byte dstBits = usedVoiceBitsByInst.GetValueOrDefault(bestDst);
                        bool faCoversDst = (dstBits & ~fa.Mask) == 0;
                        bool fbCoversSrc = (srcBits & ~fb.Mask) == 0;
                        bool faIsSubset = (fa.Mask & fb.Mask) == fa.Mask;
                        // Keep narrower mask only when it still covers every playing voice of bestDst;
                        // otherwise keep whichever mask prevents stripping the filter from active voices.
                        if ((faIsSubset && faCoversDst) || (!fbCoversSrc && faCoversDst))
                            return (bestDst, candSrc);
                    }
                }
                else if (srcIns.BakedFromInstId > 0
                    && srcIns.WtPtr == dstIns.WtPtr
                    && srcIns.PtPtr == dstIns.PtPtr
                    && srcIns.StPtr == dstIns.StPtr
                    && srcIns.FirstWave == dstIns.FirstWave
                    && srcIns.GateTimer == dstIns.GateTimer
                    && srcIns.VibDelay == dstIns.VibDelay
                    && srcIns.IsPerNoteFilter == dstIns.IsPerNoteFilter
                    && (srcIns.Ad >> 4) == (dstIns.Ad >> 4)
                    && srcIns.Sr == dstIns.Sr
                    && (srcIns.Sr >> 4) < 15
                    && (srcIns.Ad & 0xF) != (dstIns.Ad & 0xF)
                    && instById.TryGetValue(srcFam, out var baseIns)
                    && (baseIns.Sr >> 4) < 15
                    && (baseIns.Ad >> 4) == (srcIns.Ad >> 4))
                {
                    int baseD = baseIns.Ad & 0xF;
                    double srcBaseDiff = Math.Abs(Math.Log2(Stage3Fx.SidRelSecTable[srcIns.Ad & 0xF] / Stage3Fx.SidRelSecTable[baseD]));
                    double dstBaseDiff = Math.Abs(Math.Log2(Stage3Fx.SidRelSecTable[dstIns.Ad & 0xF] / Stage3Fx.SidRelSecTable[baseD]));
                    if (srcBaseDiff < dstBaseDiff)
                    {
                        return (bestDst, candSrc);
                    }
                }
            }
            return (candSrc, bestDst);
        }

        // Analyze per-(pattern, row) running instrument ownership across orderLists (handling
        // GT2 0xD0..0xDF repeats, 0xE0..0xFE transposes, 0xFF loop jump, and cold-start Inst=1)
        // so Sr-preserving merges can safely emit CmdSetSr (0x06) on free FX slots—including
        // Inst == 0 continuations—without corrupting shared or repeated patterns.
        static bool IsSrReloadNoteTrigger(TrackerRow r) =>
            r.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax
            && r.Cmd != Gt2Constants.CmdTonePorta;

        void WalkOrderList(List<List<TrackerRow>> curPatterns, byte[] ord, Action<int, int, int> onRow)
        {
            int curInst = needsDefaultInst1 ? 1 : 0;
            int repeat = 1;
            int loopTargetOi = -1;
            bool followedLoop = false;
            for (int oi = 0; oi < ord.Length; oi++)
            {
                byte b = ord[oi];
                if (b == Gt2Constants.TableEndJump)
                {
                    if (!followedLoop && oi + 1 < ord.Length)
                    {
                        loopTargetOi = ord[oi + 1];
                        if (loopTargetOi >= 0 && loopTargetOi < oi)
                        {
                            followedLoop = true;
                            oi = loopTargetOi - 1;
                            repeat = 1;
                            continue;
                        }
                    }
                    break;
                }
                if (b is >= 0xD0 and <= 0xDF)
                {
                    repeat = (b - 0xD0) + 1;
                    continue;
                }
                if (b >= 0xE0)
                    continue;
                int reps = Math.Min(repeat, 2);
                repeat = 1;
                if (b >= curPatterns.Count)
                    continue;
                var pat = curPatterns[b];
                for (int rep = 0; rep < reps; rep++)
                {
                    for (int ri = 0; ri < pat.Count; ri++)
                    {
                        TrackerRow r = pat[ri];
                        if (r.Inst > 0)
                            curInst = r.Inst;
                        onRow(b, ri, curInst);
                    }
                }
            }
        }

        (int[][] RowOwner, Dictionary<int, bool> CanPreserveSr, Dictionary<int, int> NoteOnCounts, Dictionary<int, bool> OnlyExplicitSr)
            AnalyzeInstSrRows(List<List<TrackerRow>> curPatterns)
        {
            const int ColdStartOwner = -2;
            var rowOwner = new int[curPatterns.Count][];
            for (int pid = 0; pid < curPatterns.Count; pid++)
                rowOwner[pid] = new int[curPatterns[pid].Count];

            void MarkRow(int pid, int ri, int curInst)
            {
                int owner = curInst > 0 ? curInst : ColdStartOwner;
                int prev = rowOwner[pid][ri];
                if (prev == 0)
                    rowOwner[pid][ri] = owner;
                else if (prev != owner)
                    rowOwner[pid][ri] = -1; // ambiguous shared/repeated pattern across distinct instruments
            }

            if (orderLists is { Count: > 0 })
            {
                for (int chIdx = 0; chIdx < orderLists.Count; chIdx++)
                    WalkOrderList(curPatterns, orderLists[chIdx], MarkRow);
            }
            else
            {
                for (int pid = 0; pid < curPatterns.Count; pid++)
                {
                    var pat = curPatterns[pid];
                    int curInst = needsDefaultInst1 ? 1 : 0;
                    for (int ri = 0; ri < pat.Count; ri++)
                    {
                        TrackerRow r = pat[ri];
                        if (r.Inst > 0)
                            curInst = r.Inst;
                        MarkRow(pid, ri, curInst);
                    }
                }
            }

            var canPreserve = new Dictionary<int, bool>();
            var noteCounts = new Dictionary<int, int>();
            var onlyExplicit = new Dictionary<int, bool>();
            for (int pid = 0; pid < curPatterns.Count; pid++)
            {
                var pat = curPatterns[pid];
                var owners = rowOwner[pid];
                for (int ri = 0; ri < pat.Count; ri++)
                {
                    TrackerRow r = pat[ri];
                    if (!IsSrReloadNoteTrigger(r))
                        continue;
                    int ow = owners[ri];
                    if (ow <= 0)
                        continue;
                    noteCounts[ow] = noteCounts.GetValueOrDefault(ow) + 1;
                    bool hasExplicitSr = r.Cmd == Gt2Constants.CmdSetSr;
                    bool isFreeFx = r.Cmd == Gt2Constants.CmdNone && r.Data == 0;
                    bool rowOk = hasExplicitSr || isFreeFx;
                    canPreserve[ow] = canPreserve.GetValueOrDefault(ow, true) && rowOk;
                    onlyExplicit[ow] = onlyExplicit.GetValueOrDefault(ow, true) && hasExplicitSr;
                }
            }

            // Second walk: mark any instrument that reaches an ambiguous (-1) note trigger as non-preservable.
            if (orderLists is { Count: > 0 })
            {
                for (int chIdx = 0; chIdx < orderLists.Count; chIdx++)
                {
                    WalkOrderList(curPatterns, orderLists[chIdx], (pid, ri, curInst) =>
                    {
                        if (curInst > 0 && rowOwner[pid][ri] == -1 && IsSrReloadNoteTrigger(curPatterns[pid][ri]))
                        {
                            canPreserve[curInst] = false;
                            onlyExplicit[curInst] = false;
                        }
                    });
                }
            }

            return (rowOwner, canPreserve, noteCounts, onlyExplicit);
        }

        // Pass 1.5 (lossless Sr-to-CmdSetSr collapse): only runs when > 63 instruments remain after
        // Pass 1. Collapses hardware-identical-except-Sr clones whose note-on rows already carry
        // CmdSetSr (0x06) or have a free FX slot (0x0000), keeping 100% exact per-note sustain/release
        // within the 255-byte GT2 packed pattern ceiling.
        if (usedInstIds.Count > 63)
        {
            var subLayerIdsP15 = CollectReferencedSubLayerIds(usedInstIds);
            var (rowOwnerP15, canPreserveP15, noteCountsP15, onlyExplicitP15) = AnalyzeInstSrRows(patterns);
            var srGroups = new List<List<int>>();
            foreach (int id in usedInstIds)
            {
                if (!instById.TryGetValue(id, out var curDef))
                    continue;
                bool curIsManual = manualInstrumentIds is not null && manualInstrumentIds.Contains(id);
                List<int>? match = null;
                foreach (var g in srGroups)
                {
                    int repId = g[0];
                    if (instById.TryGetValue(repId, out var repDef)
                        && curIsManual == (manualInstrumentIds is not null && manualInstrumentIds.Contains(repId))
                        && HasIdenticalHardwareExceptSr(curDef, repDef)
                        && AreSrHeadersMergeCompatible(curDef, repDef, curIsManual))
                    {
                        match = g;
                        break;
                    }
                }
                if (match is not null)
                    match.Add(id);
                else
                    srGroups.Add([id]);
            }

            var srInjectBySrc = new Dictionary<int, byte>();
            var keptAfterP15 = new List<int>(usedInstIds.Count);
            bool checkPackedLimit = orderLists is { Count: > 0 };
            List<TrackerRow>[]? simPats = null;
            if (checkPackedLimit)
            {
                simPats = new List<TrackerRow>[patterns.Count];
                for (int pid = 0; pid < patterns.Count; pid++)
                    simPats[pid] = new List<TrackerRow>(patterns[pid]);
            }
            foreach (var g in srGroups)
            {
                if (g.Count < 2)
                {
                    keptAfterP15.Add(g[0]);
                    continue;
                }
                // Keep the slot that most needs its header Sr byte (default inst 1, sub-layer, busy FX rows
                // that cannot take 0x06, highest note-on count) and collapse 0x06-preservable siblings into it.
                var ordered = g
                    .OrderBy(x => (x == 1 && needsDefaultInst1) ? 0 : 1)
                    .ThenBy(x => subLayerIdsP15.Contains(x) ? 0 : 1)
                    .ThenBy(x => canPreserveP15.GetValueOrDefault(x, true) ? 1 : 0)
                    .ThenBy(x => onlyExplicitP15.GetValueOrDefault(x, false) ? 1 : 0)
                    .ThenByDescending(x => noteCountsP15.GetValueOrDefault(x))
                    .ThenByDescending(x => instCounts.GetValueOrDefault(x))
                    .ThenBy(x => x)
                    .ToList();
                int dstId = ordered[0];
                keptAfterP15.Add(dstId);
                for (int i = 1; i < ordered.Count; i++)
                {
                    int srcId = ordered[i];
                    if ((srcId == 1 && needsDefaultInst1)
                        || subLayerIdsP15.Contains(srcId)
                        || !canPreserveP15.GetValueOrDefault(srcId, true))
                    {
                        keptAfterP15.Add(srcId);
                        continue;
                    }
                    bool needsInject = instById.TryGetValue(srcId, out var srcDef)
                        && instById.TryGetValue(dstId, out var dstDef)
                        && srcDef.Sr != dstDef.Sr;
                    if (needsInject && simPats is not null)
                    {
                        var pendingPatUpdates = new List<(int Pid, List<TrackerRow> Pat)>();
                        bool exceedsPack = false;
                        for (int pid = 0; pid < simPats.Length && !exceedsPack; pid++)
                        {
                            var pat = simPats[pid];
                            var owners = rowOwnerP15[pid];
                            bool touched = false;
                            for (int ri = 0; ri < pat.Count; ri++)
                            {
                                TrackerRow r = pat[ri];
                                if (owners[ri] == srcId && IsSrReloadNoteTrigger(r) && r.Cmd == Gt2Constants.CmdNone && r.Data == 0)
                                {
                                    touched = true;
                                    break;
                                }
                            }
                            if (!touched)
                                continue;
                            var candPat = new List<TrackerRow>(pat.Count);
                            for (int ri = 0; ri < pat.Count; ri++)
                            {
                                TrackerRow nr = pat[ri];
                                if (owners[ri] == srcId && IsSrReloadNoteTrigger(nr) && nr.Cmd == Gt2Constants.CmdNone && nr.Data == 0)
                                {
                                    nr.Cmd = Gt2Constants.CmdSetSr;
                                    nr.Data = srcDef!.Sr;
                                }
                                candPat.Add(nr);
                            }
                            if (PatternOptimizer.EstimateGt2PackedBytes(candPat) > 255)
                                exceedsPack = true;
                            else
                                pendingPatUpdates.Add((pid, candPat));
                        }
                        if (exceedsPack)
                        {
                            keptAfterP15.Add(srcId);
                            continue;
                        }
                        foreach (var (uPid, uPat) in pendingPatUpdates)
                            simPats[uPid] = uPat;
                    }
                    srMergeMap[srcId] = dstId;
                    if (needsInject)
                        srInjectBySrc[srcId] = srcDef!.Sr;
                    instCounts[dstId] = instCounts.GetValueOrDefault(dstId) + instCounts.GetValueOrDefault(srcId);
                }
            }

            if (srMergeMap.Count > 0)
            {
                int ResolveSrMerge(int x)
                {
                    while (srMergeMap.TryGetValue(x, out int nxt))
                        x = nxt;
                    return x;
                }
                var srMergedPats = new List<List<TrackerRow>>(patterns.Count);
                for (int pid = 0; pid < patterns.Count; pid++)
                {
                    var pat = patterns[pid];
                    var owners = rowOwnerP15[pid];
                    var mp = new List<TrackerRow>(pat.Count);
                    for (int ri = 0; ri < pat.Count; ri++)
                    {
                        TrackerRow nr = pat[ri];
                        int ow = owners[ri];
                        if (ow > 0
                            && srInjectBySrc.TryGetValue(ow, out byte origSr)
                            && IsSrReloadNoteTrigger(nr)
                            && nr.Cmd == Gt2Constants.CmdNone && nr.Data == 0)
                        {
                            nr.Cmd = Gt2Constants.CmdSetSr;
                            nr.Data = origSr;
                        }
                        if (nr.Inst > 0)
                            nr.Inst = (byte)ResolveSrMerge(nr.Inst);
                        mp.Add(nr);
                    }
                    srMergedPats.Add(mp);
                }
                patterns = srMergedPats;
                keptAfterP15.Sort();
                usedInstIds = keptAfterP15;
            }
        }

        // Pass 2: mergeMap populated when > 63 instruments remain.
        if (usedInstIds.Count > 63)
        {
            var (rowOwnerP2, canPreserveP2, _, _) = AnalyzeInstSrRows(patterns);
            var activeIds = new List<int>(usedInstIds);
            while (activeIds.Count > 63)
            {
                var subLayerIds = CollectReferencedSubLayerIds(activeIds);
                var (candSrc, bestDst) = PickMergePair(activeIds, activeIds, subLayerIds);

                // Never drop a busy-FX instrument's header Sr when merging into an 0x06-preservable sibling
                // of the exact same hardware family (e.g. row-0 tempo/filter command carrying S=2 vs S=14).
                if (instById.TryGetValue(candSrc, out var msIns)
                    && instById.TryGetValue(bestDst, out var mdIns)
                    && msIns.Sr != mdIns.Sr
                    && HasIdenticalHardwareExceptSr(msIns, mdIns)
                    && AreSrHeadersMergeCompatible(msIns, mdIns,
                        manualInstrumentIds is not null && (manualInstrumentIds.Contains(candSrc) || manualInstrumentIds.Contains(bestDst)))
                    && !canPreserveP2.GetValueOrDefault(candSrc, true)
                    && canPreserveP2.GetValueOrDefault(bestDst, true)
                    && !(bestDst == 1 && needsDefaultInst1)
                    && !IsProtectedSpecialInst(bestDst, subLayerIds)
                    && !(manualInstrumentIds is not null
                        && manualInstrumentIds.Contains(bestDst)
                        && !manualInstrumentIds.Contains(candSrc)))
                {
                    (candSrc, bestDst) = (bestDst, candSrc);
                }

                mergeMap[candSrc] = bestDst;
                instCounts[bestDst] = instCounts.GetValueOrDefault(bestDst) + instCounts.GetValueOrDefault(candSrc);
                usedVoiceBitsByInst[bestDst] = (byte)(usedVoiceBitsByInst.GetValueOrDefault(bestDst) | usedVoiceBitsByInst.GetValueOrDefault(candSrc));
                activeIds.Remove(candSrc);
            }

            int ResolveMerge(int x)
            {
                while (mergeMap.TryGetValue(x, out int nxt))
                    x = nxt;
                return x;
            }

            // Compute final multi-hop Sr differences after the merge loop finishes (handles A->B->C cleanly).
            var lossySrInjectBySrc = new Dictionary<int, byte>();
            foreach (int srcId in mergeMap.Keys)
            {
                int finalDst = ResolveMerge(srcId);
                if (instById.TryGetValue(srcId, out var srcInsM)
                    && instById.TryGetValue(finalDst, out var dstInsM)
                    && srcInsM.Sr != dstInsM.Sr
                    && ((dstInsM.GateTimer & 0x80) == 0 || IsNohrLfsrSafe(dstInsM.Ad, srcInsM.Sr)))
                {
                    lossySrInjectBySrc[srcId] = srcInsM.Sr;
                }
            }

            var mergedPats = new List<List<TrackerRow>>(patterns.Count);
            bool checkPackedP2 = orderLists is { Count: > 0 };
            for (int pid = 0; pid < patterns.Count; pid++)
            {
                var pat = patterns[pid];
                var owners = rowOwnerP2[pid];
                var mp = new List<TrackerRow>(pat.Count);
                for (int ri = 0; ri < pat.Count; ri++)
                {
                    TrackerRow nr = pat[ri];
                    int ow = owners[ri];
                    if (ow > 0
                        && lossySrInjectBySrc.TryGetValue(ow, out byte origSr)
                        && IsSrReloadNoteTrigger(nr)
                        && nr.Cmd == Gt2Constants.CmdNone && nr.Data == 0)
                    {
                        nr.Cmd = Gt2Constants.CmdSetSr;
                        nr.Data = origSr;
                    }
                    nr.Inst = nr.Inst > 0 ? (byte)ResolveMerge(nr.Inst) : (byte)0;
                    mp.Add(nr);
                }
                if (checkPackedP2 && PatternOptimizer.EstimateGt2PackedBytes(mp) > 255)
                {
                    // Revert newly added CmdSetSr bytes on this pattern if it would exceed GTS5's 255-byte pack cap.
                    mp.Clear();
                    for (int ri = 0; ri < pat.Count; ri++)
                    {
                        TrackerRow nr = pat[ri];
                        nr.Inst = nr.Inst > 0 ? (byte)ResolveMerge(nr.Inst) : (byte)0;
                        mp.Add(nr);
                    }
                }
                mergedPats.Add(mp);
            }
            patterns = mergedPats;
            activeIds.Sort();
            usedInstIds = activeIds;
        }

        // Track instruments whose active note-on rows carry CmdSetSr with S < 15 (never mutate Decay)
        // or S == 15 with lower Release (cap dN mutation so NoHR LFSR safety is never broken)—including
        // ambiguous shared-pattern rows (owners[ri] == -1).
        var instsWithSub15CmdSetSr = new HashSet<int>();
        var minCmdS15RByInst = new Dictionary<int, int>();
        {
            void RecordCmdSetSrGuard(int instId, TrackerRow r)
            {
                if (instId <= 0 || r.Cmd != Gt2Constants.CmdSetSr)
                    return;
                int cs = (r.Data >> 4) & 0x0F;
                int cr = r.Data & 0x0F;
                if (cs < 0x0F)
                {
                    instsWithSub15CmdSetSr.Add(instId);
                }
                else
                {
                    if (!minCmdS15RByInst.TryGetValue(instId, out int prevR) || cr < prevR)
                        minCmdS15RByInst[instId] = cr;
                }
            }

            if (orderLists is { Count: > 0 })
            {
                for (int chIdx = 0; chIdx < orderLists.Count; chIdx++)
                    WalkOrderList(patterns, orderLists[chIdx], (pid, ri, curInst) => RecordCmdSetSrGuard(curInst, patterns[pid][ri]));
            }
            else
            {
                for (int pid = 0; pid < patterns.Count; pid++)
                {
                    var pat = patterns[pid];
                    int curInst = needsDefaultInst1 ? 1 : 0;
                    for (int ri = 0; ri < pat.Count; ri++)
                    {
                        TrackerRow r = pat[ri];
                        if (r.Inst > 0)
                            curInst = r.Inst;
                        RecordCmdSetSrGuard(curInst, r);
                    }
                }
            }
        }
        double msScaleGt = multispeed == 0 ? 0.5 : multispeed;
        var tempoVals = new List<int>();
        foreach (var pat in patterns)
        {
            foreach (TrackerRow r in pat)
            {
                if (r.Cmd == Gt2Constants.CmdSetTempo && r.Data >= 3)
                {
                    tempoVals.Add(r.Data);
                }
                else if (r.Cmd == Gt2Constants.CmdSetTempo && r.Data <= 1 && stL.Count >= 1 && stR.Count >= 1)
                {
                    if (stL[0] >= 3)
                        tempoVals.Add(stL[0]);
                    if (stR[0] >= 3)
                        tempoVals.Add(stR[0]);
                }
                else if (r.Cmd == Gt2Constants.CmdFunkTempo && r.Data >= 1 && r.Data <= stL.Count && r.Data <= stR.Count)
                {
                    if (stL[r.Data - 1] >= 3)
                        tempoVals.Add(stL[r.Data - 1]);
                    if (stR[r.Data - 1] >= 3)
                        tempoVals.Add(stR[r.Data - 1]);
                }
            }
        }
        int minTempoTicks = tempoVals.Count > 0 ? tempoVals.Min() : Math.Max(3, MusicMath.RoundToInt(6.0 * msScaleGt));
        int maxLegalGt = Math.Max(1, minTempoTicks - 1);
        var (physHrGt, _) = ComputePhysicalGatetimers(multispeed, isNtsc);
        int hrGtTicks = Math.Max(1, Math.Min(physHrGt, maxLegalGt));
        int nohrSafeTicks = Math.Max(1, Math.Min(1, maxLegalGt));

        static (List<byte> NewL, List<byte> NewR, Dictionary<int, int> NewJumps, Dictionary<int, int> OldToNew) PruneTable(
            IReadOnlyList<byte> origL,
            IReadOnlyList<byte> origR,
            IReadOnlyDictionary<int, int>? origJumps,
            IEnumerable<int> entryPtrs,
            bool followF8Jump = false)
        {
            int ResolveJumpTarget(int row1Based) =>
                origJumps is not null && origJumps.TryGetValue(row1Based, out int sym)
                    ? sym
                    : (row1Based >= 1 && row1Based <= origR.Count ? origR[row1Based - 1] : 0);

            var validEntries = entryPtrs.Where(p => p >= 1 && p <= origL.Count).Distinct().OrderBy(p => p).ToList();
            var stopPrograms = new Dictionary<TableSegKey, List<int>>();
            var loopPrograms = new Dictionary<(int LoopOff, TableSegKey Seg), List<int>>();
            var complexEntries = new List<int>();

            foreach (int startPtr in validEntries)
            {
                int idx = startPtr;
                var posOf = new Dictionary<int, int>();
                var seg = new List<(byte L, byte R)>();
                string kind = "COMPLEX";
                int loopOff = 0;

                while (idx >= 1 && idx <= origL.Count && !posOf.ContainsKey(idx))
                {
                    byte lVal = origL[idx - 1];
                    int rVal = origR[idx - 1];
                    if (lVal == 0xFF)
                    {
                        int jmpTarget = ResolveJumpTarget(idx);
                        if (jmpTarget == 0)
                        {
                            kind = "STOP";
                        }
                        else if (posOf.TryGetValue(jmpTarget, out int lo))
                        {
                            kind = "LOOP";
                            loopOff = lo;
                        }
                        else
                        {
                            kind = "COMPLEX";
                        }
                        break;
                    }
                    if (followF8Jump && lVal == 0xF8)
                    {
                        kind = "COMPLEX";
                        break;
                    }
                    posOf[idx] = seg.Count;
                    seg.Add((lVal, (byte)rVal));
                    idx++;
                }

                var segKey = new TableSegKey([.. seg]);
                if (kind == "STOP")
                {
                    if (!stopPrograms.TryGetValue(segKey, out var list))
                    {
                        list = [];
                        stopPrograms[segKey] = list;
                    }
                    list.Add(startPtr);
                }
                else if (kind == "LOOP")
                {
                    var lKey = (loopOff, segKey);
                    if (!loopPrograms.TryGetValue(lKey, out var list))
                    {
                        list = [];
                        loopPrograms[lKey] = list;
                    }
                    list.Add(startPtr);
                }
                else
                {
                    complexEntries.Add(startPtr);
                }
            }

            var newL = new List<byte>();
            var newR = new List<byte>();
            var newJumps = new Dictionary<int, int>();
            var oldToNew = new Dictionary<int, int>();

            // 1. Emit linear (STOP) programs longest-first so shorter identical suffixes share rows losslessly:
            var suffixToPtr = new Dictionary<TableSegKey, int>();
            foreach (TableSegKey seg in stopPrograms.Keys.OrderByDescending(s => s.Length).ThenBy(s => s))
            {
                int basePtr;
                if (suffixToPtr.TryGetValue(seg, out int existingPtr))
                {
                    basePtr = existingPtr;
                }
                else
                {
                    basePtr = newL.Count + 1;
                    foreach (var (lv, rv) in seg.Rows)
                    {
                        newL.Add(lv);
                        newR.Add(rv);
                    }
                    newL.Add(0xFF);
                    newR.Add(0x00);
                    for (int kOff = 0; kOff <= seg.Length; kOff++)
                    {
                        var suf = new TableSegKey(seg.Rows[kOff..]);
                        suffixToPtr.TryAdd(suf, basePtr + kOff);
                    }
                }
                foreach (int sp in stopPrograms[seg])
                    oldToNew[sp] = basePtr;
            }

            // 2. Emit unique self-contained looping (LOOP) programs once each (keep int target until <=255 compaction):
            foreach (var lKey in loopPrograms.Keys.OrderBy(x => x.Seg.Length).ThenBy(x => x.LoopOff).ThenBy(x => x.Seg))
            {
                int basePtr = newL.Count + 1;
                foreach (var (lv, rv) in lKey.Seg.Rows)
                {
                    newL.Add(lv);
                    newR.Add(rv);
                }
                int absTarget = basePtr + lKey.LoopOff;
                newL.Add(0xFF);
                newR.Add(absTarget is > 0 and <= 255 ? (byte)absTarget : (byte)0x00);
                if (absTarget > 0)
                    newJumps[newL.Count] = absTarget;
                foreach (int sp in loopPrograms[lKey])
                    oldToNew[sp] = basePtr;
            }

            // 3. Verbatim fallback for any complex/external-jump entries:
            if (complexEntries.Count > 0)
            {
                var reachable = new HashSet<int>();
                foreach (int startPtr in complexEntries)
                {
                    int idx = startPtr;
                    var visited = new HashSet<int>();
                    while (idx >= 1 && idx <= origL.Count && visited.Add(idx))
                    {
                        reachable.Add(idx);
                        byte lVal = origL[idx - 1];
                        if (lVal == 0xFF || (followF8Jump && lVal == 0xF8))
                        {
                            int jmpTarget = ResolveJumpTarget(idx);
                            if (jmpTarget > 0 && !visited.Contains(jmpTarget))
                                idx = jmpTarget;
                            else
                                break;
                        }
                        else
                        {
                            idx++;
                        }
                    }
                }
                var sortedReach = reachable.OrderBy(x => x).ToList();
                int baseOff = newL.Count;
                var cMap = new Dictionary<int, int>(sortedReach.Count);
                for (int i = 0; i < sortedReach.Count; i++)
                    cMap[sortedReach[i]] = baseOff + i + 1;

                foreach (int old in sortedReach)
                {
                    byte lVal = origL[old - 1];
                    int rVal = origR[old - 1];
                    if (lVal == 0xFF || (followF8Jump && lVal == 0xF8))
                    {
                        int srcTarget = ResolveJumpTarget(old);
                        int mapped = srcTarget > 0 ? cMap.GetValueOrDefault(srcTarget, 0) : 0;
                        newL.Add(lVal);
                        newR.Add(mapped is > 0 and <= 255 ? (byte)mapped : (byte)0x00);
                        if (mapped > 0)
                            newJumps[newL.Count] = mapped;
                    }
                    else
                    {
                        newL.Add(lVal);
                        newR.Add((byte)(rVal & 0xFF));
                    }
                }
                foreach (int sp in complexEntries)
                    oldToNew[sp] = cMap[sp];
            }

            return (newL, newR, newJumps, oldToNew);
        }

        static (List<byte> NewL, List<byte> NewR, Dictionary<int, int> OldToNew) PruneSpeedTable(
            IReadOnlyList<byte> origL,
            IReadOnlyList<byte> origR,
            IEnumerable<int> entryPtrs)
        {
            var sortedReach = entryPtrs.Where(p => p >= 1 && p <= origL.Count).Distinct().OrderBy(p => p).ToList();
            var oldToNew = new Dictionary<int, int>();
            var pairToNew = new Dictionary<(byte L, byte R), int>();
            var newL = new List<byte>();
            var newR = new List<byte>();
            foreach (int old in sortedReach)
            {
                var pair = (origL[old - 1], origR[old - 1]);
                if (!pairToNew.TryGetValue(pair, out int mapped))
                {
                    newL.Add(pair.Item1);
                    newR.Add(pair.Item2);
                    mapped = newL.Count;
                    pairToNew[pair] = mapped;
                }
                oldToNew[old] = mapped;
            }

            // If deduplicated STBL still exceeds the 255-row GTS5 limit, merge nearest-neighbor
            // simple portamento entries (L == 0x00) so drum/melodic slides degrade smoothly instead of crashing.
            while (newL.Count > Gt2Constants.MaxTableRows)
            {
                int bestA = -1;
                int bestB = -1;
                int bestDist = int.MaxValue;
                for (int i = 0; i < newL.Count; i++)
                {
                    if (newL[i] != 0x00)
                        continue;
                    for (int j = i + 1; j < newL.Count; j++)
                    {
                        if (newL[j] != 0x00)
                            continue;
                        int dist = Math.Abs(newR[i] - newR[j]);
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestA = i;
                            bestB = j;
                            if (dist <= 1)
                                break;
                        }
                    }
                    if (bestDist <= 1)
                        break;
                }
                if (bestA < 0 || bestB < 0)
                    break;

                int keepPtr = bestA + 1;
                int dropPtr = bestB + 1;
                newR[bestA] = (byte)((newR[bestA] + newR[bestB] + 1) / 2);
                newL.RemoveAt(bestB);
                newR.RemoveAt(bestB);

                var keys = oldToNew.Keys.ToList();
                foreach (int k in keys)
                {
                    int cur = oldToNew[k];
                    if (cur == dropPtr)
                        oldToNew[k] = keepPtr;
                    else if (cur > dropPtr)
                        oldToNew[k] = cur - 1;
                }
            }

            return (newL, newR, oldToNew);
        }

        ((List<byte> L, List<byte> R, Dictionary<int, int> Jumps, Dictionary<int, int> Map) Wt,
         (List<byte> L, List<byte> R, Dictionary<int, int> Jumps, Dictionary<int, int> Map) Pt,
         (List<byte> L, List<byte> R, Dictionary<int, int> Jumps, Dictionary<int, int> Map) Ft,
         (List<byte> L, List<byte> R, Dictionary<int, int> Map) St,
         Dictionary<int, int> ScaledWpByInst) RunTablePruning(List<int> curInstIds, List<List<TrackerRow>> curPatterns)
        {
            var cWtPtrs = new HashSet<int>(curInstIds.Select(i => instById.TryGetValue(i, out var d) ? d.WtPtr : 0).Where(p => p > 0));
            var cPtPtrs = new HashSet<int>(curInstIds.Select(i => instById.TryGetValue(i, out var d) ? d.PtPtr : 0).Where(p => p > 0));
            var cFtPtrs = new HashSet<int>(curInstIds.Select(i => instById.TryGetValue(i, out var d) ? d.FtPtr : 0).Where(p => p > 0));
            var cStPtrs = new HashSet<int>(curInstIds.Select(i => instById.TryGetValue(i, out var d) ? d.StPtr : 0).Where(p => p > 0));

            foreach (var pat in curPatterns)
            {
                foreach (TrackerRow r in pat)
                {
                    if (r.Cmd == Gt2Constants.CmdSetTempo && r.Data <= 1)
                    {
                        if (stL.Count >= 1)
                            cStPtrs.Add(1);
                        continue;
                    }
                    if (r.Data == 0)
                        continue;
                    if (r.Cmd is 1 or 2 or 3 or 4 or 14)
                        cStPtrs.Add(r.Data);
                    else if (r.Cmd == 8)
                        cWtPtrs.Add(r.Data);
                    else if (r.Cmd == 9)
                        cPtPtrs.Add(r.Data);
                    else if (r.Cmd == 10)
                        cFtPtrs.Add(r.Data);
                }
            }

            var cScaledWp = new Dictionary<int, int>();
            List<byte>? candWtL = null;
            List<byte>? candWtR = null;
            Dictionary<int, int>? candWtJumps = null;
            Dictionary<int, int>? candMapWt = null;

            if (scaleClassicWt && msScaleGt > 1.0)
            {
                int stepWtF = Math.Max(2, MusicMath.RoundToInt(msScaleGt));
                var wtLW = new List<byte>(wtL);
                var wtRW = new List<byte>(wtR);
                var scaledWpCache = new Dictionary<int, int>();

                foreach (int oldId in curInstIds)
                {
                    if (!instById.TryGetValue(oldId, out InstrumentDef? insS))
                        continue;
                    int origWp = insS.WtPtr;
                    if (origWp <= 0
                        || insS.IsChord
                        || insS.IsAutotunedMelodic
                        || insS.IsAutotunedPerc
                        || insS.IsWtScaled
                        || (manualInstrumentIds is not null && manualInstrumentIds.Contains(oldId)))
                        continue;
                    if (scaledWpCache.TryGetValue(origWp, out int cachedWp))
                    {
                        if (cachedWp > 0)
                            cScaledWp[oldId] = cachedWp;
                        continue;
                    }

                    var segRows = new List<(byte L, byte R)>();
                    int idxW = origWp;
                    var visW = new HashSet<int>();
                    bool isLinearUnscaled = true;

                    while (idxW >= 1 && idxW <= wtL.Count && visW.Add(idxW) && segRows.Count < 16)
                    {
                        byte lwV = wtL[idxW - 1];
                        byte rwV = wtR[idxW - 1];
                        if (lwV == 0xFF)
                        {
                            if (tables.GetWtJumpTarget(idxW) != 0)
                                isLinearUnscaled = false;
                            break;
                        }
                        if (lwV <= 0x0F || lwV >= 0xF0)
                        {
                            isLinearUnscaled = false;
                            break;
                        }
                        segRows.Add((lwV, rwV));
                        idxW++;
                    }
                    if (idxW >= 1 && idxW <= wtL.Count && segRows.Count >= 16 && wtL[idxW - 1] != 0xFF)
                        isLinearUnscaled = false;

                    if (!isLinearUnscaled || segRows.Count < 2)
                    {
                        scaledWpCache[origWp] = 0;
                        continue;
                    }

                    var expRows = new List<(byte L, byte R)>();
                    for (int jW = 0; jW < segRows.Count; jW++)
                    {
                        var (lwV, rwV) = segRows[jW];
                        expRows.Add((lwV, rwV));
                        if (jW < segRows.Count - 1 && lwV is >= 0x10 and < 0xF0)
                        {
                            int remW = stepWtF - 1;
                            while (remW >= 2)
                            {
                                int dW = Math.Min(0x0F, remW - 1);
                                expRows.Add(((byte)dW, 0x80));
                                remW -= (dW + 1);
                            }
                            if (remW == 1)
                                expRows.Add((lwV, 0x80));
                        }
                    }

                    int newWp = wtLW.Count + 1;
                    foreach (var (lwN, rwN) in expRows)
                    {
                        wtLW.Add(lwN);
                        wtRW.Add(rwN);
                    }
                    wtLW.Add(0xFF);
                    wtRW.Add(0x00);
                    scaledWpCache[origWp] = newWp;
                    cScaledWp[oldId] = newWp;
                }

                if (cScaledWp.Count > 0)
                {
                    var candWtPtrs = new HashSet<int>();
                    foreach (int i in curInstIds)
                    {
                        if (instById.TryGetValue(i, out var d) && d.WtPtr > 0)
                            candWtPtrs.Add(cScaledWp.GetValueOrDefault(i, d.WtPtr));
                    }
                    foreach (var pat in curPatterns)
                    {
                        foreach (TrackerRow r in pat)
                        {
                            if (r.Cmd == 8 && r.Data > 0)
                                candWtPtrs.Add(r.Data);
                        }
                    }

                    (candWtL, candWtR, candWtJumps, candMapWt) = PruneTable(wtLW, wtRW, tables.WtJumpTargets, candWtPtrs, followF8Jump: true);
                    if (candWtL.Count > 255)
                    {
                        cScaledWp.Clear();
                        candWtL = null;
                        candWtJumps = null;
                    }
                }
            }

            var (cNWtL, cNWtR, cNWtJumps, cMapWt) = (candWtL is not null && candWtR is not null && candWtJumps is not null && candMapWt is not null)
                ? (candWtL, candWtR, candWtJumps, candMapWt)
                : PruneTable(wtL, wtR, tables.WtJumpTargets, cWtPtrs, followF8Jump: true);

            for (int i = 0; i < cNWtL.Count; i++)
            {
                byte lVal = cNWtL[i];
                byte rVal = cNWtR[i];
                if (lVal is 0xF1 or 0xF2 or 0xF3 or 0xF4 && rVal > 0)
                    cStPtrs.Add(rVal);
                else if (lVal == 0xF9 && rVal > 0)
                    cPtPtrs.Add(rVal);
                else if (lVal == 0xFA && rVal > 0)
                    cFtPtrs.Add(rVal);
            }

            var ptRes = PruneTable(ptL, ptR, tables.PtJumpTargets, cPtPtrs);
            var ftRes = PruneTable(ftL, ftR, tables.FtJumpTargets, cFtPtrs);
            var stRes = PruneSpeedTable(stL, stR, cStPtrs);
            return ((cNWtL, cNWtR, cNWtJumps, cMapWt), ptRes, ftRes, stRes, cScaledWp);
        }

        var (wtRes, ptRes, ftRes, stRes, scaledWpByInst) = RunTablePruning(usedInstIds, patterns);
        var (nWtL, nWtR, nWtJumps, mapWt) = wtRes;
        var (nPtL, nPtR, nPtJumps, mapPt) = ptRes;
        var (nFtL, nFtR, nFtJumps, mapFt) = ftRes;
        var (nStL, nStR, mapSt) = stRes;

        if (nWtL.Count > 255 || nPtL.Count > 255 || nFtL.Count > 255)
        {
            var activeIds = new List<int>(usedInstIds);
            while ((nWtL.Count > 255 || nPtL.Count > 255 || nFtL.Count > 255) && activeIds.Count > 1)
            {
                int GetPtr(InstrumentDef ins) =>
                    nWtL.Count > 255 ? ins.WtPtr : (nPtL.Count > 255 ? ins.PtPtr : ins.FtPtr);

                var cands = activeIds.Where(x => instById.TryGetValue(x, out var d) && GetPtr(d) > 0).ToList();
                if (cands.Count < 2)
                    break;

                var subLayerIds = CollectReferencedSubLayerIds(activeIds);
                var (candSrc, bestDst) = PickMergePair(cands, activeIds, subLayerIds);

                mergeMap[candSrc] = bestDst;
                instCounts[bestDst] = instCounts.GetValueOrDefault(bestDst) + instCounts.GetValueOrDefault(candSrc);
                usedVoiceBitsByInst[bestDst] = (byte)(usedVoiceBitsByInst.GetValueOrDefault(bestDst) | usedVoiceBitsByInst.GetValueOrDefault(candSrc));
                activeIds.Remove(candSrc);

                var mergedPats = new List<List<TrackerRow>>(patterns.Count);
                foreach (var pat in patterns)
                {
                    var mp = new List<TrackerRow>(pat.Count);
                    foreach (TrackerRow r in pat)
                    {
                        TrackerRow nr = r;
                        if (nr.Inst == candSrc)
                            nr.Inst = (byte)bestDst;
                        mp.Add(nr);
                    }
                    mergedPats.Add(mp);
                }
                patterns = mergedPats;
                activeIds.Sort();
                usedInstIds = activeIds;

                (wtRes, ptRes, ftRes, stRes, scaledWpByInst) = RunTablePruning(usedInstIds, patterns);
                (nWtL, nWtR, nWtJumps, mapWt) = wtRes;
                (nPtL, nPtR, nPtJumps, mapPt) = ptRes;
                (nFtL, nFtR, nFtJumps, mapFt) = ftRes;
                (nStL, nStR, mapSt) = stRes;
            }
        }

        foreach (var (tblName, tblL) in new[] { ("WTBL", nWtL), ("PTBL", nPtL), ("FTBL", nFtL), ("STBL", nStL) })
        {
            if (tblL.Count > 255)
                throw new InvalidOperationException($"Song {tblName} has {tblL.Count} rows after pruning, exceeding GoatTracker GTS5 hard limit of 255 rows!");
        }

        static void FinalizeJumpTargets(string tblName, List<byte> tblL, List<byte> tblR, Dictionary<int, int> jumps)
        {
            foreach (var (row1Based, target) in jumps)
            {
                if (row1Based < 1 || row1Based > tblL.Count)
                    continue;
                if (target < 0 || target > tblL.Count || target > 255)
                    throw new InvalidOperationException($"Song {tblName} row {row1Based:X2} has out-of-range jump target {target} (len={tblL.Count})!");
                tblR[row1Based - 1] = (byte)target;
            }
        }
        FinalizeJumpTargets("WTBL", nWtL, nWtR, nWtJumps);
        FinalizeJumpTargets("PTBL", nPtL, nPtR, nPtJumps);
        FinalizeJumpTargets("FTBL", nFtL, nFtR, nFtJumps);

        for (int idxW = 0; idxW < nWtL.Count; idxW++)
        {
            byte lw = nWtL[idxW];
            byte rw = nWtR[idxW];
            if (lw is 0xF1 or 0xF2 or 0xF3 or 0xF4 && rw > 0)
                nWtR[idxW] = (byte)mapSt.GetValueOrDefault(rw, 0);
            else if (lw == 0xF9 && rw > 0)
                nWtR[idxW] = (byte)mapPt.GetValueOrDefault(rw, 0);
            else if (lw == 0xFA && rw > 0)
                nWtR[idxW] = (byte)mapFt.GetValueOrDefault(rw, 0);
        }

        int ResolveCollapsedInst(int id) => ResolveCurrentInst(id);

        var oldToNewInst = new Dictionary<int, int>(usedInstIds.Count);
        for (int idx = 0; idx < usedInstIds.Count; idx++)
            oldToNewInst[usedInstIds[idx]] = idx + 1;

        var newInsts = new List<InstrumentDef>(usedInstIds.Count);
        for (int idx = 0; idx < usedInstIds.Count; idx++)
        {
            int oldId = usedInstIds[idx];

            InstrumentDef ins = instById[oldId].Clone();
            ins.Id = idx + 1;
            if (ins.DrumLayerInstId > 0)
                ins.DrumLayerInstId = oldToNewInst.GetValueOrDefault(ResolveCollapsedInst(ins.DrumLayerInstId), 0);
            if (ins.DualLayerInstId > 0)
                ins.DualLayerInstId = oldToNewInst.GetValueOrDefault(ResolveCollapsedInst(ins.DualLayerInstId), 0);
            if (ins.ExtraLayers is { Count: > 0 })
            {
                var remappedExtra = new List<ExtraVoiceLayerSpec>(ins.ExtraLayers.Count);
                foreach (var ex in ins.ExtraLayers)
                {
                    if (oldToNewInst.TryGetValue(ResolveCollapsedInst(ex.InstId), out int newExId))
                        remappedExtra.Add(ex with { InstId = newExId });
                }
                ins.ExtraLayers = remappedExtra.Count > 0 ? remappedExtra : null;
            }
            int effWp = scaledWpByInst.GetValueOrDefault(oldId, ins.WtPtr);
            ins.WtPtr = mapWt.GetValueOrDefault(effWp, 0);
            ins.PtPtr = mapPt.GetValueOrDefault(ins.PtPtr, 0);
            ins.FtPtr = mapFt.GetValueOrDefault(ins.FtPtr, 0);
            ins.StPtr = mapSt.GetValueOrDefault(ins.StPtr, 0);

            if (ins.IsRingmodModulator)
            {
                ins.GateTimer = 0x81;
            }
            else if (manualInstrumentIds is null || !manualInstrumentIds.Contains(oldId))
            {
                byte adV = ins.Ad;
                byte srV = ins.Sr;
                int aN = (adV >> 4) & 0x0F;
                int dN = adV & 0x0F;
                int rN = srV & 0x0F;
                if (((srV >> 4) & 0x0F) == 0x0F && !instsWithSub15CmdSetSr.Contains(oldId))
                {
                    int effMinR = minCmdS15RByInst.TryGetValue(oldId, out int cmdR) ? Math.Min(rN, cmdR) : rN;
                    dN = Math.Min(aN, effMinR);
                    ins.Ad = (byte)((aN << 4) | dN);
                }
                int gtFlags = ins.GateTimer & 0xC0;
                bool isNohr = (gtFlags & 0x80) != 0;
                if (isNohr)
                {
                    if (aN < rN)
                    {
                        ins.GateTimer = (byte)hrGtTicks;
                        if (ins.FirstWave is not (0x09 or Gt2Constants.WaveTest))
                            ins.FirstWave = 0xFF;
                    }
                    else if (IsNohrLfsrSafe(ins.Ad, ins.Sr))
                    {
                        ins.GateTimer = (byte)(gtFlags | nohrSafeTicks);
                    }
                    else
                    {
                        ins.GateTimer = (byte)(gtFlags | hrGtTicks);
                    }
                }
                else
                {
                    ins.GateTimer = (byte)(gtFlags | hrGtTicks);
                }
            }

            newInsts.Add(ins);
        }

        if (newInsts.Count > 63)
            throw new InvalidOperationException(
                $"Song uses {newInsts.Count} unique instruments after pruning, exceeding the GoatTracker GTS5 / SID format hard limit of 63 instruments!");

        var newPatterns = new List<List<TrackerRow>>(patterns.Count);
        foreach (var pat in patterns)
        {
            var newPat = new List<TrackerRow>(pat.Count);
            foreach (TrackerRow r in pat)
            {
                TrackerRow nr = r;
                nr.Inst = r.Inst > 0 ? (byte)oldToNewInst.GetValueOrDefault(r.Inst, 0) : (byte)0;
                if (r.Data > 0)
                {
                    if (r.Cmd is 1 or 2 or 3 or 4 or 14)
                        nr.Data = (byte)mapSt.GetValueOrDefault(r.Data, 0);
                    else if (r.Cmd == 8)
                        nr.Data = (byte)mapWt.GetValueOrDefault(r.Data, 0);
                    else if (r.Cmd == 9)
                        nr.Data = (byte)mapPt.GetValueOrDefault(r.Data, 0);
                    else if (r.Cmd == 10)
                        nr.Data = (byte)mapFt.GetValueOrDefault(r.Data, 0);
                }
                newPat.Add(nr);
            }
            newPatterns.Add(newPat);
        }

        var newTables = new SongTables();
        newTables.WtL.AddRange(nWtL);
        newTables.WtR.AddRange(nWtR);
        newTables.PtL.AddRange(nPtL);
        newTables.PtR.AddRange(nPtR);
        newTables.FtL.AddRange(nFtL);
        newTables.FtR.AddRange(nFtR);
        newTables.StL.AddRange(nStL);
        newTables.StR.AddRange(nStR);

        Validate6502Tables(newTables, newInsts, throwOnNoWaveform: false);

        return (newInsts, newPatterns, newTables);
    }

    /// <summary>
    /// Validates compacted GTS5/6502 table invariants: &lt;= 255 rows per table, zero out-of-range 0xFF jump targets,
    /// and zero 0xFF-&gt;0xFF jump chains/cycles (which hang the real 6502 GoatTracker player).
    /// Scans active instruments' wavetables for missing waveform bytes (0x10..0xDF), returning diagnostic warnings
    /// (or throwing when <paramref name="throwOnNoWaveform"/> is true).
    /// </summary>
    public static List<string> Validate6502Tables(
        SongTables tables,
        IReadOnlyList<InstrumentDef> instruments,
        bool throwOnNoWaveform = false)
    {
        static void CheckTable(string name, IReadOnlyList<byte> colL, IReadOnlyList<byte> colR, IReadOnlyDictionary<int, int> jumps, bool allowF8)
        {
            if (colL.Count != colR.Count)
                throw new InvalidOperationException($"6502 validator: {name} L/R length mismatch ({colL.Count} vs {colR.Count}).");
            if (colL.Count > 255)
                throw new InvalidOperationException($"6502 validator: {name} has {colL.Count} rows, exceeding GTS5 hard limit of 255.");

            for (int i = 0; i < colL.Count; i++)
            {
                byte lv = colL[i];
                if (lv != Gt2Constants.TableEndJump && !(allowF8 && lv == 0xF8))
                    continue;

                int target = jumps.TryGetValue(i + 1, out int sym) ? sym : colR[i];
                if (target == 0)
                    continue;
                if (target < 1 || target > colL.Count || target > 255)
                    throw new InvalidOperationException(
                        $"6502 validator: {name} row 0x{i + 1:X2} has out-of-range jump target 0x{target:X2} (len={colL.Count}).");

                if (lv == Gt2Constants.TableEndJump && colL[target - 1] == Gt2Constants.TableEndJump)
                    throw new InvalidOperationException(
                        $"6502 validator: {name} row 0x{i + 1:X2} jumps directly to another 0xFF row 0x{target:X2} (6502 CPU hang hazard).");
            }
        }

        CheckTable("WTBL", tables.WtL, tables.WtR, tables.WtJumpTargets, allowF8: true);
        CheckTable("PTBL", tables.PtL, tables.PtR, tables.PtJumpTargets, allowF8: false);
        CheckTable("FTBL", tables.FtL, tables.FtR, tables.FtJumpTargets, allowF8: false);
        if (tables.StL.Count > 255)
            throw new InvalidOperationException($"6502 validator: STBL has {tables.StL.Count} rows, exceeding GTS5 hard limit of 255.");

        for (int i = 0; i < tables.WtL.Count; i++)
        {
            byte lw = tables.WtL[i];
            byte rw = tables.WtR[i];
            if (lw is 0xF1 or 0xF2 or 0xF3 or 0xF4 && rw > 0 && rw > tables.StL.Count)
                throw new InvalidOperationException(
                    $"6502 validator: WTBL row 0x{i + 1:X2} (0x{lw:X2}) references out-of-range STBL pointer 0x{rw:X2} (STBL len={tables.StL.Count}).");
        }

        var warnings = new List<string>();
        foreach (InstrumentDef ins in instruments)
        {
            if (ins.WtPtr < 1 || ins.WtPtr > tables.WtL.Count)
                continue;
            bool hasExplicitFw = ins.FirstWave is >= 0x10 and < 0xF0;
            bool hasWtWave = false;
            int idx = ins.WtPtr;
            var seen = new HashSet<int>();
            while (idx >= 1 && idx <= tables.WtL.Count && seen.Add(idx))
            {
                byte lw = tables.WtL[idx - 1];
                if (lw is >= 0x10 and < 0xE0)
                {
                    hasWtWave = true;
                    break;
                }
                if (lw == Gt2Constants.TableEndJump || lw == 0xF8)
                {
                    int tgt = tables.GetWtJumpTarget(idx);
                    if (tgt <= 0 || tgt > tables.WtL.Count)
                        break;
                    idx = tgt;
                    continue;
                }
                if (lw == 0xF7)
                {
                    // 0xF7 (CMD_SET_WAVE) sets the live voice waveform directly from WtR.
                    byte rw = idx <= tables.WtR.Count ? tables.WtR[idx - 1] : (byte)0;
                    if (rw is >= 0x10 and < 0xF0)
                    {
                        hasWtWave = true;
                        break;
                    }
                }
                idx++;
            }
            if (!hasExplicitFw && !hasWtWave)
            {
                string msg = $"6502 validator: Instrument {ins.Id:X2} '{ins.Name}' (WT={ins.WtPtr:X2}, FW={ins.FirstWave:X2}) has no explicit waveform byte (0x10..0xDF).";
                warnings.Add(msg);
                if (throwOnNoWaveform)
                    throw new InvalidOperationException(msg);
            }
        }

        return warnings;
    }

    /// <summary>
    /// Compacts raw unpruned tables on a deep playback-snapshot clone for live preview without modifying
    /// caller instruments, TrackerRow arrays, or interactive Tracker IDs.
    /// </summary>
    public static (IReadOnlyList<InstrumentDef> Instruments, TrackerRow[][] ChRows, SongTables Tables) CompactForPlaybackSnapshot(
        IReadOnlyList<InstrumentDef> instruments,
        TrackerRow[][] chRows,
        int totalRows,
        SongTables tables,
        int multispeed = 1,
        bool isNtsc = false)
    {
        bool needsCompaction = tables.WtL.Count > 255
            || tables.PtL.Count > 255
            || tables.FtL.Count > 255
            || tables.StL.Count > 255
            || tables.HasJumpTargetAbove255();

        if (!needsCompaction)
        {
            try
            {
                Validate6502Tables(tables, instruments, throwOnNoWaveform: false);
                return (instruments, chRows, tables);
            }
            catch (InvalidOperationException)
            {
                needsCompaction = true;
            }
        }

        // Pass 1 continuous pattern per channel so Inst == 0 continuation notes are never split across
        // artificial 64-row boundaries (which would falsely trigger needsDefaultInst1).
        int nCh = chRows.Length;
        var patterns = new List<List<TrackerRow>>(nCh);
        for (int ch = 0; ch < nCh; ch++)
        {
            var col = chRows[ch];
            var pat = new List<TrackerRow>(totalRows);
            for (int ri = 0; ri < totalRows; ri++)
                pat.Add(ri < col.Length ? col[ri] : new TrackerRow { Note = Gt2Constants.NoteRest });
            patterns.Add(pat);
        }

        var instClones = instruments.Select(i => i.Clone()).ToList();
        // Protect all instruments from ADSR/GateTimer/FirstWave mutation in PruneUnusedInstrumentsAndTables
        // so live playback does not jump audibly across the 255-row compaction threshold.
        var preserveAllInsts = instClones.Select(i => i.Id).ToHashSet();
        var tableClone = tables.Clone();
        var (prunedInsts, prunedPatterns, prunedTables) = PruneUnusedInstrumentsAndTables(
            instClones,
            patterns,
            tableClone,
            multispeed: multispeed,
            manualInstrumentIds: preserveAllInsts,
            isNtsc: isNtsc,
            scaleClassicWt: false);

        var snapRows = new TrackerRow[nCh][];
        for (int ch = 0; ch < nCh; ch++)
        {
            var dst = new TrackerRow[totalRows];
            var pat = prunedPatterns[ch];
            int count = Math.Min(pat.Count, totalRows);
            for (int k = 0; k < count; k++)
                dst[k] = pat[k];
            for (int k = count; k < totalRows; k++)
                dst[k] = new TrackerRow { Note = Gt2Constants.NoteRest };
            snapRows[ch] = dst;
        }

        return (prunedInsts, snapRows, prunedTables);
    }
}
