using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

/// <summary>
/// Stateless Core utility for relocating GT2 instrument tables, materializing
/// <see cref="ProjectInstrumentSnapshot"/> entries into <see cref="SongTables"/>,
/// applying <see cref="ProjectInstrumentsData"/> to export pipelines, and compacting used instruments.
/// </summary>
public static unsafe class ProjectInstrumentApplier
{
    internal static byte RelativizeWtOperand(byte w, byte n, int wtPtr, int ptPtr, int ftPtr) =>
        RelativizeWtOperand(w, n, wtPtr, ptPtr, ftPtr, out _);

    internal static byte RelativizeWtOperand(byte w, byte n, int wtPtr, int ptPtr, int ftPtr, out bool isExternal)
    {
        isExternal = false;
        if (n == 0)
            return 0;
        switch (w)
        {
            case 0xF8:
                if (wtPtr > 0 && n >= wtPtr)
                    return (byte)Math.Clamp(n - wtPtr + 1, 1, Gt2Constants.MaxTableRows);
                isExternal = true;
                return n;
            case 0xF9:
                if (ptPtr > 0 && n >= ptPtr)
                    return (byte)Math.Clamp(n - ptPtr + 1, 1, Gt2Constants.MaxTableRows);
                isExternal = true;
                return n;
            case 0xFA:
                if (ftPtr > 0 && n >= ftPtr)
                    return (byte)Math.Clamp(n - ftPtr + 1, 1, Gt2Constants.MaxTableRows);
                isExternal = true;
                return n;
            default:
                return n;
        }
    }

    internal static List<(byte Wave, byte Note)> ReadWavetableStepsFromTables(
        SongTables tables,
        int wtPtr,
        int ptPtr = 0,
        int ftPtr = 0,
        HashSet<int>? externalSteps = null)
    {
        var wt = new List<(byte Wave, byte Note)>();
        externalSteps?.Clear();
        if (wtPtr <= 0)
            return wt;
        int idx = wtPtr - 1;
        int step = 0;
        while (idx < tables.WtL.Count && step < 32)
        {
            byte w = tables.WtL[idx];
            byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
            if (w == Gt2Constants.TableEndJump)
            {
                int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                bool isExternalLoop = jumpTgt > 0 && jumpTgt < wtPtr;
                if (isExternalLoop)
                    externalSteps?.Add(wt.Count);
                byte loopRel = jumpTgt <= 0
                    ? (byte)0
                    : (isExternalLoop
                        ? (byte)Math.Clamp(jumpTgt, 1, 255)
                        : (byte)Math.Clamp(jumpTgt - wtPtr + 1, 1, Math.Max(1, wt.Count)));
                wt.Add((Gt2Constants.TableEndJump, loopRel));
                break;
            }
            if (w == 0xF8)
            {
                int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                bool isExternalOp = jumpTgt > 0 && jumpTgt < wtPtr;
                if (isExternalOp)
                    externalSteps?.Add(wt.Count);
                byte relN = jumpTgt <= 0
                    ? (byte)0
                    : (isExternalOp
                        ? (byte)Math.Clamp(jumpTgt, 1, 255)
                        : (byte)Math.Clamp(jumpTgt - wtPtr + 1, 1, 255));
                wt.Add((w, relN));
                idx++;
                step++;
                continue;
            }
            byte relN2 = RelativizeWtOperand(w, n, wtPtr, ptPtr, ftPtr, out bool isExternalOp2);
            if (isExternalOp2)
                externalSteps?.Add(wt.Count);
            wt.Add((w, relN2));
            idx++;
            step++;
        }
        return wt;
    }

    internal static bool TableSequenceMatches(
        IReadOnlyList<byte> tblL,
        IReadOnlyList<byte> tblR,
        int ptr,
        int len,
        byte* expectedL,
        byte* expectedR,
        sbyte expectedLoop,
        IReadOnlyDictionary<int, int>? jumpTargets = null)
    {
        if (ptr < 1 || len <= 0)
            return false;
        int effLen = Math.Min(len, 16);
        int startIdx = ptr - 1;
        if (startIdx + effLen + 1 > tblL.Count || startIdx + effLen + 1 > tblR.Count)
            return false;
        for (int i = 0; i < effLen; i++)
        {
            if (tblL[startIdx + i] != expectedL[i] || tblR[startIdx + i] != expectedR[i])
                return false;
        }
        int expectedJump = expectedLoop >= 0 && expectedLoop < effLen
            ? (ptr + expectedLoop)
            : 0;
        int jumpRow1Based = ptr + effLen;
        int actualJump = jumpTargets is not null && jumpTargets.TryGetValue(jumpRow1Based, out int sym)
            ? sym
            : tblR[startIdx + effLen];
        return tblL[startIdx + effLen] == Gt2Constants.TableEndJump
            && actualJump == expectedJump;
    }

    internal static byte RelocateWtOperand(byte w, byte n, int wtBase, int ptBase, int ftBase, bool isExternal = false)
    {
        if (n == 0 || isExternal)
            return n;
        return w switch
        {
            Gt2Constants.TableEndJump or 0xF8 when wtBase > 0 =>
                (byte)Math.Clamp(wtBase + n - 1, 1, Gt2Constants.MaxTableRows),
            0xF9 when ptBase > 0 =>
                (byte)Math.Clamp(ptBase + n - 1, 1, Gt2Constants.MaxTableRows),
            0xFA when ftBase > 0 =>
                (byte)Math.Clamp(ftBase + n - 1, 1, Gt2Constants.MaxTableRows),
            _ => n,
        };
    }

    internal static bool IsMatchingExternalJumpInTable(
        byte w, byte n, byte tblL, byte tblR, int wtBase, int ptBase, int ftBase)
    {
        if (n == 0 || tblL != w || tblR != n)
            return false;
        return w switch
        {
            Gt2Constants.TableEndJump or 0xF8 => wtBase <= 0 || n < wtBase,
            0xF9 => ptBase <= 0 || n < ptBase,
            0xFA => ftBase <= 0 || n < ftBase,
            _ => false,
        };
    }

    internal static void ApplyCustomInstrumentToTables(
        InstrumentDef clone,
        SongTables tables,
        TableEmitter emitter,
        bool is6581,
        IReadOnlyList<(byte Wave, byte Note)>? customWt,
        NativeSidGenome? customG,
        NativeFilterSpec? customF,
        IReadOnlySet<int>? externalWtSteps = null)
    {
        if (customG is { } gVal)
        {
            var g = gVal;
            if (g.PtLen > 0 && g.PtL[0] >= 0x80 && g.PtL[0] != Gt2Constants.TableEndJump)
            {
                g.PtInit = (ushort)(((g.PtL[0] & 0x0F) << 8) | g.PtR[0]);
            }

            if (clone.PtPtr == 0 && g.PtInit == 0 && g.PtLfoSpeed == 0 && g.PtAttDelta == 0 && g.PtLen == 0)
            {
                clone.PtPtr = 0;
            }
            else if (clone.PtPtr > 0 || GenomeTables.GenomeUsesPulse(in g) || g.PtLen > 0)
            {
                bool ptMatches = false;
                if (clone.PtPtr >= 1 && clone.PtPtr <= tables.PtL.Count)
                {
                    if (g.PtLen > 0)
                    {
                        ptMatches = TableSequenceMatches(tables.PtL, tables.PtR, clone.PtPtr, g.PtLen, g.PtL, g.PtR, g.PtLoop, tables.PtJumpTargets);
                    }
                    else
                    {
                        var (curG, _, _, _) = GenomeTables.ReadGenomeDetailed(clone, tables);
                        ptMatches = curG.PtLen == 0
                            && curG.PtInit == g.PtInit
                            && curG.PtAttTicks == g.PtAttTicks
                            && curG.PtAttDelta == g.PtAttDelta
                            && curG.PtLfoTicks == g.PtLfoTicks
                            && curG.PtLfoSpeed == g.PtLfoSpeed;
                    }
                }
                if (!ptMatches)
                    clone.PtPtr = emitter.AppendPulseTable(tables, in g);
            }

            if (g.HasVib != 0 && g.VibShift > 0)
            {
                byte vibCmp = g.VibCmp >= 2 ? g.VibCmp : (byte)4;
                byte stL = (byte)(0x80 | (vibCmp & 0x7F));
                byte stR = Math.Clamp(g.VibShift, (byte)2, (byte)7);
                bool stMatches = clone.StPtr >= 1
                    && clone.StPtr <= tables.StL.Count
                    && clone.StPtr <= tables.StR.Count
                    && tables.StL[clone.StPtr - 1] == stL
                    && tables.StR[clone.StPtr - 1] == stR;
                if (!stMatches && tables.StL.Count < Gt2Constants.MaxTableRows)
                    clone.StPtr = emitter.AppendVibratoSpeedRow(tables, vibCmp, g.VibShift);
            }
            else if (clone.StPtr >= 1
                     && clone.StPtr <= tables.StL.Count
                     && (tables.StL[clone.StPtr - 1] & 0x80) == 0)
            {
                // Preserve explicit non-vibrato speedtable binding (e.g., 16-bit porta or swing row).
            }
            else
            {
                clone.StPtr = 0;
            }
        }

        if (customF is { } f)
        {
            if (f.FiltEnabled != 0)
            {
                bool ftMatches = false;
                if (clone.IsPerNoteFilter && clone.FtPtr >= 1 && clone.FtPtr <= tables.FtL.Count)
                {
                    if (f.FtLen > 0)
                    {
                        ftMatches = TableSequenceMatches(tables.FtL, tables.FtR, clone.FtPtr, f.FtLen, f.FtL, f.FtR, f.FtLoop, tables.FtJumpTargets);
                    }
                    else
                    {
                        var (_, curF, _, _) = GenomeTables.ReadGenomeDetailed(clone, tables);
                        ftMatches = curF.FtLen == 0
                            && curF.FiltEnabled != 0
                            && curF.FiltMode == f.FiltMode
                            && curF.FiltCutoff == f.FiltCutoff
                            && curF.FiltRes == f.FiltRes
                            && curF.FiltVoiceMask == f.FiltVoiceMask
                            && curF.FiltEnvStart == f.FiltEnvStart
                            && curF.FiltEnvTicks == f.FiltEnvTicks
                            && curF.FiltEnvStep == f.FiltEnvStep
                            && curF.FiltEnvDelta == f.FiltEnvDelta
                            && curF.FiltLfoTicks == f.FiltLfoTicks
                            && curF.FiltLfoSpeed == f.FiltLfoSpeed
                            && curF.FiltStage2Delay == f.FiltStage2Delay
                            && curF.FiltStage2Mode == f.FiltStage2Mode
                            && curF.FiltStage2Cutoff == f.FiltStage2Cutoff
                            && curF.FiltStage2ResMask == f.FiltStage2ResMask;
                    }
                }
                if (!ftMatches)
                {
                    int ftPtr = emitter.AppendFilterProgram(tables, in f, is6581);
                    clone.FtPtr = ftPtr;
                    clone.IsPerNoteFilter = ftPtr > 0;
                }
            }
            else
            {
                clone.FtPtr = 0;
                clone.IsPerNoteFilter = false;
            }
        }

        if (customWt is { Count: > 0 })
        {
            bool alreadyPresent = false;
            int basePtr = clone.WtPtr;
            if (basePtr > 0)
            {
                int baseIdx = basePtr - 1;
                if (baseIdx + customWt.Count <= tables.WtL.Count && baseIdx + customWt.Count <= tables.WtR.Count)
                {
                    alreadyPresent = true;
                    for (int wi = 0; wi < customWt.Count; wi++)
                    {
                        var (w, n) = customWt[wi];
                        bool stepIsExternal = externalWtSteps?.Contains(wi) == true
                            || (externalWtSteps is null
                                && IsMatchingExternalJumpInTable(w, n, tables.WtL[baseIdx + wi], tables.WtR[baseIdx + wi], basePtr, clone.PtPtr, clone.FtPtr));
                        if (w is Gt2Constants.TableEndJump or 0xF8)
                        {
                            int expectedTarget = n == 0 ? 0 : (stepIsExternal ? n : basePtr + n - 1);
                            if (tables.WtL[baseIdx + wi] != w || tables.GetWtJumpTarget(basePtr + wi) != expectedTarget)
                            {
                                alreadyPresent = false;
                                break;
                            }
                            continue;
                        }
                        byte expectedNr = RelocateWtOperand(w, n, basePtr, clone.PtPtr, clone.FtPtr, stepIsExternal);
                        if (tables.WtL[baseIdx + wi] != w || tables.WtR[baseIdx + wi] != expectedNr)
                        {
                            alreadyPresent = false;
                            break;
                        }
                    }
                }
            }

            if (alreadyPresent)
            {
                clone.WtPtr = basePtr;
            }
            else
            {
                int startPtr = tables.WtL.Count + 1;
                for (int wi = 0; wi < customWt.Count; wi++)
                {
                    var (w, n) = customWt[wi];
                    bool stepIsExternal = externalWtSteps?.Contains(wi) == true;
                    if (w == Gt2Constants.TableEndJump)
                    {
                        int target = n == 0 ? 0 : (stepIsExternal ? n : startPtr + n - 1);
                        tables.AppendWtJump(target);
                        continue;
                    }
                    if (w == 0xF8)
                    {
                        int target = n == 0 ? 0 : (stepIsExternal ? n : startPtr + n - 1);
                        tables.WtL.Add(0xF8);
                        tables.WtR.Add(target <= Gt2Constants.MaxTableRows ? (byte)target : (byte)0);
                        if (target > Gt2Constants.MaxTableRows)
                            tables.WtJumpTargets[tables.WtL.Count] = target;
                        continue;
                    }
                    byte nr = RelocateWtOperand(w, n, startPtr, clone.PtPtr, clone.FtPtr, stepIsExternal);
                    tables.WtL.Add(w);
                    tables.WtR.Add(nr);
                }
                clone.WtPtr = startPtr;
            }
        }
    }

    internal static List<(byte Wave, byte Note)>? ExtractWavetableSteps(ProjectInstrumentSnapshot snap)
    {
        if (snap.Wavetable.Count > 0)
            return snap.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
        if (snap.Genome.WtRows.Count > 0)
        {
            int wtLen = Math.Clamp(snap.Genome.WtRows.Count, 1, 16);
            var wt = new List<(byte Wave, byte Note)>(wtLen + 1);
            for (int i = 0; i < wtLen; i++)
                wt.Add((snap.Genome.WtRows[i].Wave, snap.Genome.WtRows[i].Note));
            byte loopTarget = snap.Genome.WtLoop >= 0 && snap.Genome.WtLoop < wtLen
                ? (byte)(snap.Genome.WtLoop + 1)
                : (byte)0;
            wt.Add((Gt2Constants.TableEndJump, loopTarget));
            return wt;
        }
        return null;
    }

    internal static HashSet<int>? ExtractExternalWavetableSteps(
        ProjectInstrumentSnapshot snap,
        SongTables? tables = null,
        int wtPtr = 0,
        int ptPtr = 0,
        int ftPtr = 0)
    {
        if (snap.ExternalWtSteps is { Count: > 0 } explicitSteps)
            return [.. explicitSteps];
        var wt = snap.Wavetable;
        if (wt.Count == 0)
            return null;

        bool hasPopulatedGenomeWt = snap.Genome.WtRows.Count > 0;
        HashSet<int>? externalSteps = null;
        for (int i = 0; i < wt.Count; i++)
        {
            byte w = wt[i].Wave;
            byte n = wt[i].Note;
            bool isExt = false;
            if (w == Gt2Constants.TableEndJump && n > 0 && hasPopulatedGenomeWt && snap.Genome.WtLoop < 0)
            {
                isExt = true;
            }
            else if (w is 0xF8 or 0xF9 or 0xFA
                     && n > 0
                     && i < snap.Genome.WtRows.Count
                     && snap.Genome.WtRows[i].Wave == w
                     && snap.Genome.WtRows[i].Note == 0)
            {
                isExt = true;
            }
            else if (tables is not null && wtPtr > 0)
            {
                int rowIdx = wtPtr - 1 + i;
                if (rowIdx < tables.WtL.Count
                    && rowIdx < tables.WtR.Count
                    && IsMatchingExternalJumpInTable(w, n, tables.WtL[rowIdx], tables.WtR[rowIdx], wtPtr, ptPtr, ftPtr))
                {
                    isExt = true;
                }
            }

            if (isExt)
                (externalSteps ??= []).Add(i);
        }
        return externalSteps;
    }

    internal static void ApplyCustomWavetableToGenome(
        ref NativeSidGenome g,
        IReadOnlyList<(byte Wave, byte Note)> customWt,
        IReadOnlySet<int>? externalWtSteps = null,
        bool sanitizeExternalJumps = false)
    {
        int wtCount = 0;
        sbyte loop = -1;
        for (int i = 0; i < customWt.Count; i++)
        {
            var (w, n) = customWt[i];
            if (w == Gt2Constants.TableEndJump)
            {
                bool isExternalLoop = externalWtSteps?.Contains(i) == true;
                loop = (sbyte)(!isExternalLoop && n > 0 ? Math.Min(wtCount - 1, n - 1) : -1);
                break;
            }
            if (wtCount >= 16)
                break;
            bool isExternalOp = sanitizeExternalJumps
                && externalWtSteps?.Contains(i) == true
                && w is 0xF8 or 0xF9 or 0xFA;
            g.WtWave[wtCount] = w;
            g.WtNote[wtCount] = isExternalOp ? (byte)0 : n;
            wtCount++;
        }
        g.WtLen = (byte)Math.Max(1, wtCount);
        g.WtLoop = loop;
        if (wtCount == 0)
        {
            g.WtWave[0] = 0x21;
            g.WtNote[0] = 0x00;
            g.WtLoop = -1;
        }
    }

    internal static bool HasNonZeroFilterData(SidFontFilterData f) =>
        f.Enabled != 0
        || f.Mode != 0
        || f.Cutoff != 0
        || f.Res != 0
        || f.VoiceMask != 0
        || f.EnvStart != 0
        || f.EnvTicks != 0
        || f.EnvStep != 0
        || f.EnvDelta != 0
        || f.LfoTicks != 0
        || f.LfoSpeed != 0
        || f.Stage2Delay != 0
        || f.Stage2Mode != 0
        || f.Stage2Cutoff != 0
        || f.Stage2ResMask != 0
        || f.FtLoop.HasValue
        || f.FtRows is { Count: > 0 };

    private static InstrumentDef MaterializeSnapshotToTables(
        ProjectInstrumentSnapshot snap,
        int entryId,
        SongTables tables,
        TableEmitter emitter,
        bool is6581,
        bool resetExistingPtrs,
        IReadOnlyDictionary<int, InstrumentVariantRule>? variantRules,
        int? fallbackWtPtr = null,
        bool preserveCustomSpeedPtr = false,
        bool preserveCustomFilterPtr = false)
    {
        var clone = snap.Def.Clone();
        if (entryId > 0)
            clone.Id = entryId;
        if (resetExistingPtrs)
        {
            clone.WtPtr = 0;
            clone.PtPtr = 0;
            clone.FtPtr = preserveCustomFilterPtr && clone.FtPtr >= 1 && clone.FtPtr <= tables.FtL.Count
                ? clone.FtPtr
                : 0;
            if (clone.FtPtr == 0)
                clone.IsPerNoteFilter = false;
            clone.StPtr = preserveCustomSpeedPtr && clone.StPtr >= 1 && clone.StPtr <= tables.StL.Count
                ? clone.StPtr
                : 0;
        }
        else
        {
            if (clone.WtPtr <= 0 && fallbackWtPtr is > 0)
                clone.WtPtr = fallbackWtPtr.Value;
            if (clone.PtPtr > tables.PtL.Count)
                clone.PtPtr = 0;
            if (clone.FtPtr > tables.FtL.Count)
            {
                clone.FtPtr = 0;
                clone.IsPerNoteFilter = false;
            }
            if (clone.StPtr > tables.StL.Count)
                clone.StPtr = 0;
        }

        if (variantRules is not null && variantRules.TryGetValue(clone.Id, out var vr))
            clone.AutoVariantRule = vr;

        var wt = ExtractWavetableSteps(snap);
        if (!resetExistingPtrs && wt is null && clone.WtPtr > tables.WtL.Count)
            clone.WtPtr = 0;

        var externalWtSteps = ExtractExternalWavetableSteps(snap, tables, clone.WtPtr, clone.PtPtr, clone.FtPtr);

        NativeSidGenome g = snap.Genome.ToNative();
        if (wt is { Count: > 0 } && g.WtLen == 0)
            ApplyCustomWavetableToGenome(ref g, wt, externalWtSteps);
        NativeFilterSpec f = snap.Filter.ToNative();

        ApplyCustomInstrumentToTables(clone, tables, emitter, is6581, wt, g, f, externalWtSteps);
        return clone;
    }

    public static HashSet<int> ApplyProjectInstrumentsToExport(
        List<InstrumentDef> instruments,
        SongTables tables,
        ProjectInstrumentsData? data,
        bool is6581 = false,
        bool standaloneMode = false,
        bool isImportedSng = false)
    {
        var manualIds = new HashSet<int>();
        if (data is null || (!data.ManualInstrumentMode && data.Entries.Count == 0 && data.SpeedTable is not { Count: > 0 } && data.FilterTable is not { Count: > 0 }))
            return manualIds;

        if (standaloneMode && !isImportedSng)
        {
            instruments.Clear();
            tables.WtL.Clear();
            tables.WtR.Clear();
            tables.WtJumpTargets.Clear();
            tables.PtL.Clear();
            tables.PtR.Clear();
            tables.PtJumpTargets.Clear();
            tables.FtL.Clear();
            tables.FtR.Clear();
            tables.FtJumpTargets.Clear();
            tables.StL.Clear();
            tables.StR.Clear();

            bool hasCustomSt = data.SpeedTable is { Count: > 0 };
            if (data.SpeedTable is { Count: > 0 } speedRows)
            {
                foreach (var row in speedRows.Take(Gt2Constants.MaxTableRows))
                {
                    tables.StL.Add(row.Wave);
                    tables.StR.Add(row.Note);
                }
            }

            bool hasCustomFt = data.FilterTable is { Count: > 0 };
            if (data.FilterTable is { Count: > 0 } filterRows)
            {
                foreach (var row in filterRows.Take(Gt2Constants.MaxTableRows))
                {
                    tables.FtL.Add(row.Wave);
                    tables.FtR.Add(row.Note);
                }
            }

            var cleanEmitter = new TableEmitter(tables);
            foreach (var entry in data.Entries.OrderBy(e => e.Id))
            {
                var snap = entry.Current ?? entry.Baseline;
                var clone = MaterializeSnapshotToTables(
                    snap,
                    entry.Id,
                    tables,
                    cleanEmitter,
                    is6581,
                    resetExistingPtrs: true,
                    data.VariantRules,
                    preserveCustomSpeedPtr: hasCustomSt,
                    preserveCustomFilterPtr: hasCustomFt);
                instruments.Add(clone);
                manualIds.Add(clone.Id);
            }

            instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
            return manualIds;
        }

        if (data.SpeedTable is { Count: > 0 } stRows)
        {
            tables.StL.Clear();
            tables.StR.Clear();
            foreach (var row in stRows.Take(Gt2Constants.MaxTableRows))
            {
                tables.StL.Add(row.Wave);
                tables.StR.Add(row.Note);
            }
        }

        if (data.FilterTable is { Count: > 0 } ftRows)
        {
            tables.FtL.Clear();
            tables.FtR.Clear();
            tables.FtJumpTargets.Clear();
            foreach (var row in ftRows.Take(Gt2Constants.MaxTableRows))
            {
                tables.FtL.Add(row.Wave);
                tables.FtR.Add(row.Note);
            }
        }

        var emitter = new TableEmitter(tables);

        if (data.ManualInstrumentMode)
        {
            var allowed = data.ManualAllowedIds.Count > 0
                ? data.ManualAllowedIds.ToHashSet()
                : data.Entries.Select(e => e.Id).ToHashSet();
            instruments.RemoveAll(i => !allowed.Contains(i.Id)
                && !(i.BakedFromInstId > 0 && allowed.Contains(i.BakedFromInstId)));
        }

        foreach (var entry in data.Entries.OrderBy(e => e.Id))
        {
            int idx = instruments.FindIndex(i => i.Id == entry.Id);
            bool isManualSource = entry.Provenance?.SourceKind is "free" or "bank" or "ins" or "manual";
            bool shouldApply = entry.Current is not null
                || data.ManualInstrumentMode
                || isManualSource
                || (standaloneMode && isImportedSng && idx < 0);

            if (!shouldApply)
                continue;

            var snap = entry.Current ?? entry.Baseline;
            int? fallbackWtPtr = idx >= 0 && instruments[idx].WtPtr > 0 ? instruments[idx].WtPtr : null;
            var clone = MaterializeSnapshotToTables(
                snap,
                entry.Id,
                tables,
                emitter,
                is6581,
                resetExistingPtrs: false,
                data.VariantRules,
                fallbackWtPtr: fallbackWtPtr);

            if (idx >= 0)
                instruments[idx] = clone;
            else
                instruments.Add(clone);
            manualIds.Add(clone.Id);
        }

        instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
        return manualIds;
    }

    internal static void CompactUsedInstruments(
        TrackerRow[][] chRows,
        List<InstrumentDef> instruments,
        HashSet<int>? preservedIds = null,
        bool keepStableIds = false)
    {
        var usedIds = new SortedSet<int>();
        for (int ch = 0; ch < chRows.Length; ch++)
            foreach (var row in chRows[ch])
                if (row.Inst > 0) usedIds.Add(row.Inst);
        if (preservedIds is { Count: > 0 })
        {
            foreach (int pid in preservedIds)
                if (instruments.Any(i => i.Id == pid)) usedIds.Add(pid);
        }
        bool addedLayer;
        do
        {
            addedLayer = false;
            foreach (var ins in instruments)
            {
                if (!usedIds.Contains(ins.Id)) continue;
                if (ins.DualLayerInstId > 0 && instruments.Any(i => i.Id == ins.DualLayerInstId))
                    addedLayer |= usedIds.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in ins.ExtraLayers)
                    {
                        if (ex.InstId > 0 && instruments.Any(i => i.Id == ex.InstId))
                            addedLayer |= usedIds.Add(ex.InstId);
                    }
                }
            }
        } while (addedLayer);
        if (usedIds.Count == 0)
            return;

        // When external IDs (customized/manual Synth instruments, TrackerCellOverrides, or StrophePlan) are present,
        // keep existing IDs stable so those references never silently point to a different instrument.
        if (preservedIds is { Count: > 0 } || keepStableIds)
        {
            var kept = instruments.Where(ins => usedIds.Contains(ins.Id)).ToList();
            instruments.Clear();
            instruments.AddRange(kept);
            return;
        }

        var idMap = new Dictionary<int, int>(usedIds.Count);
        int nextId = 1;
        foreach (int oldId in usedIds)
            idMap[oldId] = nextId++;

        for (int ch = 0; ch < chRows.Length; ch++)
        {
            var rows = chRows[ch];
            for (int r = 0; r < rows.Length; r++)
            {
                if (rows[r].Inst > 0 && idMap.TryGetValue(rows[r].Inst, out int mapped))
                    rows[r].Inst = (byte)mapped;
            }
        }

        var compacted = new List<InstrumentDef>(usedIds.Count);
        foreach (var ins in instruments)
        {
            if (!idMap.TryGetValue(ins.Id, out int newId))
                continue;
            ins.Id = newId;
            if (ins.DualLayerInstId > 0)
                ins.DualLayerInstId = idMap.TryGetValue(ins.DualLayerInstId, out int newDualId) ? newDualId : 0;
            if (ins.BakedFromInstId > 0)
                ins.BakedFromInstId = idMap.TryGetValue(ins.BakedFromInstId, out int newBakedId) ? newBakedId : 0;
            if (ins.ExtraLayers is { Count: > 0 })
            {
                var remappedExtra = new List<ExtraVoiceLayerSpec>(ins.ExtraLayers.Count);
                foreach (var ex in ins.ExtraLayers)
                {
                    if (idMap.TryGetValue(ex.InstId, out int newExId))
                        remappedExtra.Add(ex with { InstId = newExId });
                }
                ins.ExtraLayers = remappedExtra.Count > 0 ? remappedExtra : null;
            }
            if (ins.AutoVariantRule is { GroupId: > 0 } ar && idMap.TryGetValue(ar.GroupId, out int newGid))
                ins.AutoVariantRule = ar with { GroupId = newGid };
            compacted.Add(ins);
        }
        instruments.Clear();
        instruments.AddRange(compacted);
    }
}
