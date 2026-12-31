using System.Numerics;

namespace ChipForge.Core.Autotune;

public sealed class ChipPartitionTask
{
    public required int SecId { get; init; }
    public required string ProgKey { get; init; }
    public int? DominantProg { get; init; }
    public int RoleCh { get; init; } // 0 = Lead, 1 = Harmony, 2 = Bass
    public double TotalActiveRows { get; init; } = 1.0;
    public double CentroidHz { get; init; } = 440.0;
    public double MeanPan { get; init; } = 64.0;
    public bool HasExplicitPan { get; init; }
    /// <summary>
    /// Dominant SID hardware filter mode (<c>0x10</c>=LP, <c>0x20</c>=BP, <c>0x40</c>=HP, or bitwise
    /// combinations; <c>0</c>=unfiltered/unspecified). When a section has multiple distinct nonzero modes
    /// on multi-SID targets, <see cref="ChipPartitioner"/> isolates incompatible modes on separate chips.
    /// </summary>
    public byte PrimaryFilterMode { get; init; }
    /// <summary>
    /// Dominant initial filter cutoff byte (<c>1..255</c>; <c>0</c>=unspecified) paired with
    /// <see cref="PrimaryFilterMode"/>. When set, <see cref="ChipPartitioner"/> penalizes sharing a
    /// single SID hardware filter between instruments with far-apart cutoffs (even in the same mode).
    /// </summary>
    public byte PrimaryFilterCutoff { get; init; }
    public int ChipIdx { get; set; }
    public int LocalRoleCh { get; set; }
    public object? Tag { get; init; }
}

public sealed class ChipPartitionResult
{
    public required Dictionary<int, Dictionary<int, List<ChipPartitionTask>>> TasksByChipSec { get; init; }
    public required Dictionary<(int ChipIdx, int SecId), double> ChipCentroids { get; init; }
    public required Dictionary<(int SecId, string ProgKey), int> ChipAffinity { get; init; }
}

/// <summary>
/// Physically grounded Multi-SID chip partitioning (<c>numSids</c> in 1..3):
/// <list type="bullet">
///   <item><description><c>spectral</c>: Per-section optimal 1D weighted Otsu (2-means) or 3-means clustering on <c>log2(centroid_hz)</c>.</description></item>
///   <item><description><c>orchestral</c>: Song-wide stable stereo stage with optional MIDI CC 10 panning, Center-First (SID 3) &amp; L/R symmetry.</description></item>
/// </list>
/// </summary>
public static class ChipPartitioner
{
    private static readonly float[] Resid6581Fc =
    [
        0, 128, 256, 384, 512, 640, 768, 832, 896, 960, 992, 1008, 1016, 1023,
        1024, 1032, 1056, 1088, 1120, 1152, 1280, 1408, 1536, 1664, 1792, 1920, 2047
    ];

    private static readonly float[] Resid6581Hz =
    [
        220, 230, 250, 300, 420, 780, 1600, 2300, 3200, 4300, 5000, 5400, 5700, 6000,
        4600, 4800, 5300, 6000, 6600, 7200, 9500, 12000, 14500, 16000, 17100, 17700, 18000
    ];

    private static readonly float[] Resid8580Fc =
    [
        0, 32, 64, 96, 128, 160, 192, 256, 320, 384, 512, 640, 768, 896,
        1024, 1152, 1280, 1408, 1536, 1664, 1792, 1920, 1984, 2040, 2047
    ];

    private static readonly float[] Resid8580Hz =
    [
        30, 330, 672, 920, 1218, 1486, 1753, 2246, 2694, 3178, 4141, 5220, 6261, 7266,
        8157, 9158, 9948, 10805, 11544, 12131, 12748, 13396, 13480, 13620, 13650
    ];

    /// <summary>
    /// Exact reSID cutoff calibration for GT2's 8-bit filter cutoff byte (11-bit SID FC = cutoffByte &lt;&lt; 3).
    /// </summary>
    public static double CutoffByteToHz(byte cutoffByte, bool is6581)
    {
        float fc11 = Math.Min(2047.0f, cutoffByte * 8.0f);
        float[] xs = is6581 ? Resid6581Fc : Resid8580Fc;
        float[] ys = is6581 ? Resid6581Hz : Resid8580Hz;
        if (fc11 <= xs[0]) return ys[0];
        if (fc11 >= xs[^1]) return ys[^1];
        for (int i = 0; i < xs.Length - 1; i++)
        {
            if (fc11 <= xs[i + 1])
            {
                float span = Math.Max(1e-6f, xs[i + 1] - xs[i]);
                float t = (fc11 - xs[i]) / span;
                return ys[i] + t * (ys[i + 1] - ys[i]);
            }
        }
        return ys[^1];
    }

    /// <summary>
    /// Computes the spectral centroid in Hz from a mono waveform using a Hann-windowed radix-2 FFT
    /// (up to 1024 samples), falling back to MIDI pitch frequency when the signal is silent or too short.
    /// </summary>
    public static double ComputeSpectralCentroidHz(ReadOnlySpan<float> samples, uint sampleRate, int fallbackMidiPitch = 60)
    {
        double fallbackHz = 440.0 * Math.Pow(2.0, (fallbackMidiPitch - 69.0) / 12.0);
        if (samples.Length < 64 || sampleRate < 1000)
            return fallbackHz;

        const int fftSize = 1024;
        int n = Math.Min(fftSize, samples.Length);
        var re = new double[fftSize];
        var im = new double[fftSize];
        double energy = 0.0;
        for (int i = 0; i < n; i++)
        {
            double win = CoreAudioMath.HannWindow(i, n);
            float s = float.IsFinite(samples[i]) ? samples[i] : 0.0f;
            double v = s * win;
            energy += v * v;
            re[i] = v;
        }
        if (!double.IsFinite(energy) || energy < 1e-10)
            return fallbackHz;

        CoreAudioMath.Radix2Fft(re, im);

        double num = 0.0;
        double den = 0.0;
        int half = fftSize / 2;
        double binHz = sampleRate / (double)fftSize;
        for (int k = 1; k < half; k++)
        {
            double mag = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
            double hz = k * binHz;
            num += hz * mag;
            den += mag;
        }
        double centroid = den > 1e-12 ? num / den : fallbackHz;
        return double.IsFinite(centroid) ? Math.Clamp(centroid, 40.0, sampleRate * 0.45) : fallbackHz;
    }

    public static ChipPartitionResult PartitionSectionTasksByChip(
        IReadOnlyDictionary<int, List<ChipPartitionTask>> tasksBySec,
        int numSids = 2,
        string stereoStage = "spectral")
    {
        numSids = Math.Clamp(numSids, 1, 3);
        var tasksByChipSec = new Dictionary<int, Dictionary<int, List<ChipPartitionTask>>>();
        for (int c = 0; c < numSids; c++)
            tasksByChipSec[c] = [];

        var chipCentroids = new Dictionary<(int ChipIdx, int SecId), double>();
        var chipAffinity = new Dictionary<(int SecId, string ProgKey), int>();
        string stageMode = string.IsNullOrWhiteSpace(stereoStage)
            ? "spectral"
            : stereoStage.Trim().ToLowerInvariant();

        static string CanonInstKey(ChipPartitionTask t) =>
            t.DominantProg is { } dp ? dp.ToString() : t.ProgKey;

        Dictionary<string, int>? songWideProgsChip = null;
        if (numSids >= 2 && stageMode == "orchestral")
        {
            var progStats = new Dictionary<string, (double W, double LogCSum, double[] RoleW, double PanSum, bool HasPan, Dictionary<byte, double> ModeW, Dictionary<byte, double> CutW, double FiltW)>(StringComparer.Ordinal);
            foreach (var secTasks in tasksBySec.Values)
            {
                foreach (var t in secTasks)
                {
                    string pt = CanonInstKey(t);
                    double wt = double.IsFinite(t.TotalActiveRows) ? Math.Max(1.0, t.TotalActiveRows) : 1.0;
                    double cHz = double.IsFinite(t.CentroidHz) ? Math.Max(40.0, t.CentroidHz) : 440.0;
                    double lc = Math.Log2(cHz);
                    double panVal = double.IsFinite(t.MeanPan) ? Math.Clamp(t.MeanPan, 0.0, 127.0) : 64.0;
                    int rch = Math.Abs(t.RoleCh) % 3;
                    if (!progStats.TryGetValue(pt, out var st))
                    {
                        st = (0.0, 0.0, new double[3], 0.0, false, new Dictionary<byte, double>(), new Dictionary<byte, double>(), 0.0);
                    }
                    st.W += wt;
                    st.LogCSum += wt * lc;
                    st.RoleW[rch] += wt;
                    st.PanSum += wt * panVal;
                    st.HasPan |= t.HasExplicitPan;
                    byte fm = (byte)(t.PrimaryFilterMode & 0x70);
                    if (fm != 0)
                    {
                        st.FiltW += wt;
                        st.ModeW[fm] = st.ModeW.GetValueOrDefault(fm) + wt;
                        if (t.PrimaryFilterCutoff > 0)
                            st.CutW[t.PrimaryFilterCutoff] = st.CutW.GetValueOrDefault(t.PrimaryFilterCutoff) + wt;
                    }
                    progStats[pt] = st;
                }
            }

            songWideProgsChip = new Dictionary<string, int>(StringComparer.Ordinal);
            if (progStats.Count > 0)
            {
                var globalGroups = new List<(double LogC, double W, int DomRole, string Pt, double PanG, bool HasPan, byte FilterMode, byte FilterCutoff)>(progStats.Count);
                foreach (var (pt, st) in progStats)
                {
                    double wg = st.W;
                    double logC = st.LogCSum / Math.Max(1e-9, wg);
                    int domRole = 0;
                    for (int r = 1; r < 3; r++)
                    {
                        if (st.RoleW[r] > st.RoleW[domRole])
                            domRole = r;
                    }
                    double panG = st.PanSum / Math.Max(1e-9, wg);
                    byte domMode = 0;
                    byte domCut = 0;
                    if (st.ModeW.Count > 0 && st.FiltW >= (wg - st.FiltW))
                    {
                        domMode = st.ModeW.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                        if (st.CutW.Count > 0)
                            domCut = st.CutW.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                    }
                    globalGroups.Add((logC, wg, domRole, pt, panG, st.HasPan, domMode, domCut));
                }
                globalGroups.Sort((a, b) =>
                {
                    int cmp = a.LogC.CompareTo(b.LogC);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Pt, b.Pt);
                });

                double minPan = globalGroups.Min(g => g.PanG);
                double maxPan = globalGroups.Max(g => g.PanG);
                bool hasGenuineCc10Pan = globalGroups.Count >= 2
                    && globalGroups.Any(g => g.HasPan)
                    && (maxPan - minPan) >= 24.0;

                bool panAssigned = false;
                if (hasGenuineCc10Pan)
                {
                    var candMap = new Dictionary<string, int>(StringComparer.Ordinal);
                    if (numSids == 3)
                    {
                        foreach (var g in globalGroups)
                        {
                            if (g.PanG <= 47.0)
                                candMap[g.Pt] = 0;
                            else if (g.PanG >= 81.0)
                                candMap[g.Pt] = 1;
                            else
                                candMap[g.Pt] = 2;
                        }
                        if (candMap.Values.Distinct().Count() >= 2)
                        {
                            foreach (var kv in candMap)
                                songWideProgsChip[kv.Key] = kv.Value;
                            panAssigned = true;
                        }
                    }
                    else
                    {
                        double[] wSide = [0.0, 0.0];
                        var centerCands = new List<(double W, double Pan, string Pt)>();
                        foreach (var g in globalGroups)
                        {
                            if (g.PanG < 60.0)
                            {
                                candMap[g.Pt] = 0;
                                wSide[0] += g.W;
                            }
                            else if (g.PanG > 68.0)
                            {
                                candMap[g.Pt] = 1;
                                wSide[1] += g.W;
                            }
                            else
                            {
                                centerCands.Add((g.W, g.PanG, g.Pt));
                            }
                        }
                        foreach (var (wg, _, pt) in centerCands.OrderByDescending(x => x.W))
                        {
                            int pick = wSide[0] <= wSide[1] ? 0 : 1;
                            candMap[pt] = pick;
                            wSide[pick] += wg;
                        }
                        if (candMap.Values.Distinct().Count() >= 2)
                        {
                            foreach (var kv in candMap)
                                songWideProgsChip[kv.Key] = kv.Value;
                            panAssigned = true;
                        }
                    }
                }

                if (!panAssigned)
                {
                    int distinctGlobalModes = globalGroups
                        .Where(g => g.FilterMode != 0)
                        .Select(g => g.FilterMode)
                        .Distinct()
                        .Count();
                    int distinctGlobalCutoffs = globalGroups
                        .Where(g => g.FilterMode != 0 && g.FilterCutoff > 0)
                        .Select(g => g.FilterCutoff)
                        .Distinct()
                        .Count();
                    if (distinctGlobalModes >= 2 || distinctGlobalCutoffs >= 2)
                    {
                        var assigned = AssignGroupsByFilterMode(
                            globalGroups.Select(g => (g.LogC, g.W, g.Pt, g.FilterMode, g.FilterCutoff)).ToList(),
                            numSids);
                        foreach (var kv in assigned)
                            songWideProgsChip[kv.Key] = kv.Value;
                    }
                    else if (numSids == 3 && globalGroups.Count >= 3)
                    {
                        var leadCands = globalGroups.Where(g => g.DomRole == 0).ToList();
                        var bassCands = globalGroups.Where(g => g.DomRole == 2).ToList();
                        var centerPts = new HashSet<string>(StringComparer.Ordinal);
                        string? primaryLeadPt = leadCands.Count > 0 ? leadCands.MaxBy(g => g.W).Pt : null;
                        string? primaryBassPt = bassCands.Count > 0 ? bassCands.MaxBy(g => g.W).Pt : null;
                        if (primaryLeadPt is not null)
                            centerPts.Add(primaryLeadPt);
                        if (primaryBassPt is not null)
                            centerPts.Add(primaryBassPt);
                        if (centerPts.Count == 0)
                            centerPts.Add(globalGroups.MaxBy(g => g.W).Pt);

                        var sideGroups = globalGroups.Where(g => !centerPts.Contains(g.Pt)).ToList();
                        if (sideGroups.Count == 1 && centerPts.Count >= 2)
                        {
                            string anchorPt = primaryLeadPt ?? globalGroups.Where(g => centerPts.Contains(g.Pt)).MaxBy(g => g.W).Pt;
                            centerPts = new HashSet<string>(StringComparer.Ordinal) { anchorPt };
                            sideGroups = globalGroups.Where(g => !centerPts.Contains(g.Pt)).ToList();
                        }

                        foreach (string pt in centerPts)
                            songWideProgsChip[pt] = 2;

                        if (sideGroups.Count == 1)
                        {
                            songWideProgsChip[sideGroups[0].Pt] = 2;
                        }
                        else if (sideGroups.Count >= 2)
                        {
                            int bestK = Best2MeansSplit(
                                sideGroups.Select(g => (g.LogC, g.W)).ToList(),
                                sideGroups.Count >= 3 ? 0.22 : 0.0);
                            for (int i = 0; i < sideGroups.Count; i++)
                                songWideProgsChip[sideGroups[i].Pt] = i < bestK ? 0 : 1;
                        }
                    }
                    else
                    {
                        if (globalGroups.Count == 1)
                        {
                            songWideProgsChip[globalGroups[0].Pt] = numSids == 3 ? 2 : 0;
                        }
                        else
                        {
                            int bestK = Best2MeansSplit(
                                globalGroups.Select(g => (g.LogC, g.W)).ToList(),
                                globalGroups.Count >= 3 ? 0.22 : 0.0);
                            for (int i = 0; i < globalGroups.Count; i++)
                                songWideProgsChip[globalGroups[i].Pt] = i < bestK ? 0 : 1;
                        }
                    }
                }
            }
        }

        foreach (int secId in tasksBySec.Keys.OrderBy(k => k))
        {
            var secTasks = tasksBySec[secId];
            if (secTasks.Count == 0)
                continue;

            if (numSids == 1)
            {
                foreach (var t in secTasks)
                {
                    t.ChipIdx = 0;
                    t.LocalRoleCh = DualSid.LocalVoiceOf(t.RoleCh);
                    chipAffinity[(secId, t.ProgKey)] = 0;
                }
                tasksByChipSec[0][secId] = [.. secTasks];
                double totW = secTasks.Sum(t => Math.Max(1.0, t.TotalActiveRows));
                chipCentroids[(0, secId)] = secTasks.Sum(t => t.CentroidHz * Math.Max(1.0, t.TotalActiveRows)) / Math.Max(1e-6, totW);
                continue;
            }

            if (songWideProgsChip is not null)
            {
                var byChip = new Dictionary<int, List<ChipPartitionTask>>();
                for (int c = 0; c < numSids; c++)
                    byChip[c] = [];

                foreach (var t in secTasks)
                {
                    int cIdx = songWideProgsChip.TryGetValue(CanonInstKey(t), out int mapped) ? mapped : 0;
                    t.ChipIdx = cIdx;
                    t.LocalRoleCh = DualSid.LocalVoiceOf(t.RoleCh);
                    chipAffinity[(secId, t.ProgKey)] = cIdx;
                    byChip[cIdx].Add(t);
                }
                for (int cIdx = 0; cIdx < numSids; cIdx++)
                {
                    if (byChip[cIdx].Count > 0)
                    {
                        tasksByChipSec[cIdx][secId] = byChip[cIdx];
                        double wc = byChip[cIdx].Sum(t => Math.Max(1.0, t.TotalActiveRows));
                        chipCentroids[(cIdx, secId)] = byChip[cIdx].Sum(t => t.CentroidHz * Math.Max(1.0, t.TotalActiveRows)) / Math.Max(1e-6, wc);
                    }
                }
                continue;
            }

            // Spectral mode: group atomically by ProgKey within this section
            var byProgs = new Dictionary<string, List<ChipPartitionTask>>(StringComparer.Ordinal);
            foreach (var t in secTasks)
            {
                if (!byProgs.TryGetValue(t.ProgKey, out var list))
                {
                    list = [];
                    byProgs[t.ProgKey] = list;
                }
                list.Add(t);
            }

            var atomicGroups = new List<(double LogC, double CentHz, double W, string ProgKey, byte FilterMode, byte FilterCutoff, List<ChipPartitionTask> Tasks)>(byProgs.Count);
            foreach (var (pk, gTasks) in byProgs)
            {
                double wg = gTasks.Sum(t => Math.Max(1.0, t.TotalActiveRows));
                double centHz = gTasks.Sum(t => t.CentroidHz * Math.Max(1.0, t.TotalActiveRows)) / Math.Max(1e-6, wg);
                double logC = Math.Log2(Math.Max(40.0, centHz));

                var modeW = new Dictionary<byte, double>();
                var cutW = new Dictionary<byte, double>();
                double filtW = 0.0;
                foreach (var gt in gTasks)
                {
                    byte m = (byte)(gt.PrimaryFilterMode & 0x70);
                    if (m == 0)
                        continue;
                    double tw = Math.Max(1.0, gt.TotalActiveRows);
                    filtW += tw;
                    modeW[m] = modeW.GetValueOrDefault(m) + tw;
                    if (gt.PrimaryFilterCutoff > 0)
                        cutW[gt.PrimaryFilterCutoff] = cutW.GetValueOrDefault(gt.PrimaryFilterCutoff) + tw;
                }
                byte domMode = 0;
                byte domCut = 0;
                if (modeW.Count > 0 && filtW >= (wg - filtW))
                {
                    domMode = modeW.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                    if (cutW.Count > 0)
                        domCut = cutW.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                }

                atomicGroups.Add((logC, centHz, wg, pk, domMode, domCut, gTasks));
            }
            atomicGroups.Sort((a, b) =>
            {
                int cmp = a.LogC.CompareTo(b.LogC);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.ProgKey, b.ProgKey);
            });

            var specByChip = new Dictionary<int, List<ChipPartitionTask>>();
            for (int c = 0; c < numSids; c++)
                specByChip[c] = [];

            int distinctFilterModes = atomicGroups
                .Where(g => g.FilterMode != 0)
                .Select(g => g.FilterMode)
                .Distinct()
                .Count();
            int distinctFilterCutoffs = atomicGroups
                .Where(g => g.FilterMode != 0 && g.FilterCutoff > 0)
                .Select(g => g.FilterCutoff)
                .Distinct()
                .Count();

            if (atomicGroups.Count == 1)
            {
                int soloChip = numSids == 3 ? 2 : 0;
                var (_, _, _, pk, _, _, gTasks) = atomicGroups[0];
                foreach (var t in gTasks)
                {
                    t.ChipIdx = soloChip;
                    t.LocalRoleCh = DualSid.LocalVoiceOf(t.RoleCh);
                    specByChip[soloChip].Add(t);
                }
                chipAffinity[(secId, pk)] = soloChip;
            }
            else if (numSids >= 2 && (distinctFilterModes >= 2 || distinctFilterCutoffs >= 2))
            {
                var assigned = AssignGroupsByFilterMode(
                    atomicGroups.Select(g => (g.LogC, g.W, g.ProgKey, g.FilterMode, g.FilterCutoff)).ToList(),
                    numSids);
                foreach (var (_, _, _, pk, _, _, gTasks) in atomicGroups)
                {
                    int cIdx = assigned[pk];
                    chipAffinity[(secId, pk)] = cIdx;
                    foreach (var t in gTasks)
                    {
                        t.ChipIdx = cIdx;
                        t.LocalRoleCh = DualSid.LocalVoiceOf(t.RoleCh);
                        specByChip[cIdx].Add(t);
                    }
                }
            }
            else if (numSids == 3 && atomicGroups.Count >= 3)
            {
                var (k1Best, k2Best) = Best3MeansSplit(
                    atomicGroups.Select(g => (g.LogC, g.W)).ToList(),
                    atomicGroups.Count >= 5 ? 0.12 : 0.0);

                for (int idxG = 0; idxG < atomicGroups.Count; idxG++)
                {
                    int cIdx = idxG < k1Best ? 0 : (idxG < k2Best ? 1 : 2);
                    var (_, _, _, pk, _, _, gTasks) = atomicGroups[idxG];
                    chipAffinity[(secId, pk)] = cIdx;
                    foreach (var t in gTasks)
                    {
                        t.ChipIdx = cIdx;
                        t.LocalRoleCh = DualSid.LocalVoiceOf(t.RoleCh);
                        specByChip[cIdx].Add(t);
                    }
                }
            }
            else
            {
                int bestK = Best2MeansSplit(
                    atomicGroups.Select(g => (g.LogC, g.W)).ToList(),
                    atomicGroups.Count >= 3 ? 0.18 : 0.0);

                for (int idxG = 0; idxG < atomicGroups.Count; idxG++)
                {
                    int cIdx = idxG < bestK ? 0 : 1;
                    var (_, _, _, pk, _, _, gTasks) = atomicGroups[idxG];
                    chipAffinity[(secId, pk)] = cIdx;
                    foreach (var t in gTasks)
                    {
                        t.ChipIdx = cIdx;
                        t.LocalRoleCh = DualSid.LocalVoiceOf(t.RoleCh);
                        specByChip[cIdx].Add(t);
                    }
                }
            }

            for (int cIdx = 0; cIdx < numSids; cIdx++)
            {
                if (specByChip[cIdx].Count > 0)
                {
                    tasksByChipSec[cIdx][secId] = specByChip[cIdx];
                    double wc = specByChip[cIdx].Sum(t => Math.Max(1.0, t.TotalActiveRows));
                    chipCentroids[(cIdx, secId)] = specByChip[cIdx].Sum(t => t.CentroidHz * Math.Max(1.0, t.TotalActiveRows)) / Math.Max(1e-6, wc);
                }
            }
        }

        return new ChipPartitionResult
        {
            TasksByChipSec = tasksByChipSec,
            ChipCentroids = chipCentroids,
            ChipAffinity = chipAffinity,
        };
    }

    private static Dictionary<string, int> AssignGroupsByFilterMode(
        List<(double LogC, double W, string Key, byte FilterMode, byte FilterCutoff)> groupsInput,
        int numSids)
    {
        var result = new Dictionary<string, int>(groupsInput.Count, StringComparer.Ordinal);
        var dryGroups = new List<(double LogC, double W, string Key, byte FilterMode, byte FilterCutoff)>();
        var filtGroups = new List<(double LogC, double W, string Key, byte FilterMode, byte FilterCutoff)>();
        var byMode = new Dictionary<byte, List<(double LogC, double W, string Key, byte FilterMode, byte FilterCutoff)>>();
        foreach (var g in groupsInput)
        {
            if (g.FilterMode == 0)
            {
                dryGroups.Add(g);
                continue;
            }
            filtGroups.Add(g);
            if (!byMode.TryGetValue(g.FilterMode, out var list))
            {
                list = [];
                byMode[g.FilterMode] = list;
            }
            list.Add(g);
        }

        var modeClusters = byMode
            .Select(kv =>
            {
                double mw = kv.Value.Sum(g => g.W);
                double mLogC = kv.Value.Sum(g => g.W * g.LogC) / Math.Max(1e-9, mw);
                kv.Value.Sort((a, b) =>
                {
                    int cmp = a.LogC.CompareTo(b.LogC);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
                });
                return (Mode: kv.Key, W: mw, LogC: mLogC, Groups: kv.Value);
            })
            .OrderBy(m => m.LogC)
            .ThenBy(m => m.Mode)
            .ToList();

        var chipW = new double[numSids];
        var chipLogCSum = new double[numSids];

        void PlaceGroup((double LogC, double W, string Key, byte FilterMode, byte FilterCutoff) g, int cIdx)
        {
            result[g.Key] = cIdx;
            chipW[cIdx] += g.W;
            chipLogCSum[cIdx] += g.W * g.LogC;
        }

        static double ModeMismatch(byte a, byte b)
        {
            if (a == b)
                return 0.0;
            int inter = BitOperations.PopCount((uint)(a & b));
            int union = BitOperations.PopCount((uint)(a | b));
            return union > 0 ? 1.0 - (inter / (double)union) : 1.0;
        }

        static double CutoffMismatch(byte cutA, byte cutB)
        {
            if (cutA == 0 || cutB == 0 || cutA == cutB)
                return 0.0;
            // Use calibrated reSID 8580 Hz mapping (includes physical 30 Hz offset) for octave distance.
            double hzA = CutoffByteToHz(cutA, is6581: false);
            double hzB = CutoffByteToHz(cutB, is6581: false);
            double oct = Math.Abs(Math.Log2(Math.Max(1.0, hzA) / Math.Max(1.0, hzB)));
            return 0.45 * Math.Min(1.0, oct / 2.0);
        }

        static int[] SearchPartition(double[] weights, double[] logCs, double[,] pairMismatch, int chipCount)
        {
            int n = weights.Length;
            var bestAssign = new int[n];
            var curAssign = new int[n];
            double bestCost = double.PositiveInfinity;
            double totalW = Math.Max(1e-9, weights.Sum());

            void Recurse(int idx, int maxUsedChip)
            {
                if (idx == n)
                {
                    if (maxUsedChip + 1 < chipCount)
                        return;
                    double mismatchCost = 0.0;
                    double specCost = 0.0;
                    for (int c = 0; c < chipCount; c++)
                    {
                        double cw = 0.0, cLogSum = 0.0;
                        for (int i = 0; i < n; i++)
                        {
                            if (curAssign[i] != c)
                                continue;
                            cw += weights[i];
                            cLogSum += weights[i] * logCs[i];
                            for (int j = i + 1; j < n; j++)
                            {
                                if (curAssign[j] == c)
                                    mismatchCost += weights[i] * weights[j] * pairMismatch[i, j];
                            }
                        }
                        if (cw > 0.0)
                        {
                            double mu = cLogSum / cw;
                            for (int i = 0; i < n; i++)
                            {
                                if (curAssign[i] == c)
                                {
                                    double d = logCs[i] - mu;
                                    specCost += weights[i] * d * d;
                                }
                            }
                        }
                    }
                    double totalCost = mismatchCost / (totalW * totalW) * 100.0 + specCost / totalW;
                    if (totalCost < bestCost)
                    {
                        bestCost = totalCost;
                        Array.Copy(curAssign, bestAssign, n);
                    }
                    return;
                }

                // Canonical symmetry-breaking assignment ordered by ascending centroid.
                int limit = Math.Min(chipCount - 1, maxUsedChip + 1);
                for (int c = 0; c <= limit; c++)
                {
                    curAssign[idx] = c;
                    Recurse(idx + 1, Math.Max(maxUsedChip, c));
                }
            }

            Recurse(0, -1);
            return bestAssign;
        }

        // Exact symmetry-breaking search covers up to 9 filtered groups (S(9,3) = 3025 partitions).
        bool hasCutoffTelemetry = filtGroups.Count(g => g.FilterCutoff > 0) >= 2;
        if (hasCutoffTelemetry && filtGroups.Count > numSids && filtGroups.Count <= 9)
        {
            filtGroups.Sort((a, b) =>
            {
                int cmp = a.LogC.CompareTo(b.LogC);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });
            int fgCount = filtGroups.Count;
            var weightsG = new double[fgCount];
            var logCsG = new double[fgCount];
            var pairMismatchG = new double[fgCount, fgCount];
            for (int i = 0; i < fgCount; i++)
            {
                weightsG[i] = filtGroups[i].W;
                logCsG[i] = filtGroups[i].LogC;
                for (int j = i + 1; j < fgCount; j++)
                {
                    double mm = ModeMismatch(filtGroups[i].FilterMode, filtGroups[j].FilterMode)
                        + CutoffMismatch(filtGroups[i].FilterCutoff, filtGroups[j].FilterCutoff);
                    pairMismatchG[i, j] = mm;
                    pairMismatchG[j, i] = mm;
                }
            }

            int[] bestAssignG = SearchPartition(weightsG, logCsG, pairMismatchG, numSids);
            for (int i = 0; i < fgCount; i++)
                PlaceGroup(filtGroups[i], bestAssignG[i]);
        }
        else if (hasCutoffTelemetry && filtGroups.Count >= 2 && filtGroups.Count <= numSids)
        {
            // Fewer or equal filtered groups than SID chips with distinct cutoffs: isolate one per chip.
            filtGroups.Sort((a, b) =>
            {
                int cmp = a.LogC.CompareTo(b.LogC);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });
            for (int i = 0; i < filtGroups.Count; i++)
                PlaceGroup(filtGroups[i], i);
        }
        else if (modeClusters.Count <= numSids)
        {
            // Every distinct hardware filter mode gets at least one dedicated SID chip.
            var chipAlloc = Enumerable.Repeat(1, modeClusters.Count).ToArray();
            int spare = numSids - modeClusters.Count;
            while (spare > 0)
            {
                int bestIdx = -1;
                double bestScore = -1.0;
                for (int i = 0; i < modeClusters.Count; i++)
                {
                    if (modeClusters[i].Groups.Count <= chipAlloc[i])
                        continue;
                    double score = (modeClusters[i].Groups.Count / (double)chipAlloc[i]) * 1e6 + modeClusters[i].W / chipAlloc[i];
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
                if (bestIdx < 0)
                    break;
                chipAlloc[bestIdx]++;
                spare--;
            }

            int nextChip = 0;
            for (int i = 0; i < modeClusters.Count; i++)
            {
                var groups = modeClusters[i].Groups;
                int span = chipAlloc[i];
                if (span == 1 || groups.Count <= 1)
                {
                    foreach (var g in groups)
                        PlaceGroup(g, nextChip);
                }
                else if (span == 2)
                {
                    int k = Best2MeansSplit(groups.Select(g => (g.LogC, g.W)).ToList(), groups.Count >= 3 ? 0.18 : 0.0);
                    for (int gi = 0; gi < groups.Count; gi++)
                        PlaceGroup(groups[gi], gi < k ? nextChip : nextChip + 1);
                }
                else
                {
                    var (k1, k2) = Best3MeansSplit(groups.Select(g => (g.LogC, g.W)).ToList(), groups.Count >= 5 ? 0.12 : 0.0);
                    for (int gi = 0; gi < groups.Count; gi++)
                        PlaceGroup(groups[gi], gi < k1 ? nextChip : (gi < k2 ? nextChip + 1 : nextChip + 2));
                }
                nextChip += span;
            }
        }
        else
        {
            // More distinct modes than physical SID chips (at most 7 nonzero 3-bit mode masks):
            // exact search minimizing pairwise mode-bitmask Jaccard mismatch weighted by active rows,
            // breaking ties by spectral centroid variance.
            int m = modeClusters.Count;
            var weightsM = new double[m];
            var logCsM = new double[m];
            var pairMismatchM = new double[m, m];
            for (int i = 0; i < m; i++)
            {
                weightsM[i] = modeClusters[i].W;
                logCsM[i] = modeClusters[i].LogC;
                for (int j = i + 1; j < m; j++)
                {
                    double mm = ModeMismatch(modeClusters[i].Mode, modeClusters[j].Mode);
                    pairMismatchM[i, j] = mm;
                    pairMismatchM[j, i] = mm;
                }
            }

            int[] bestAssign = SearchPartition(weightsM, logCsM, pairMismatchM, numSids);
            for (int i = 0; i < m; i++)
            {
                int cIdx = bestAssign[i];
                foreach (var g in modeClusters[i].Groups)
                    PlaceGroup(g, cIdx);
            }
        }

        // Unfiltered (mode == 0) groups bypass $D417 without mode conflicts: assign to any empty chip
        // first, otherwise to the chip with the closest spectral centroid (lowest load breaks ties).
        foreach (var g in dryGroups)
        {
            int bestChip = -1;
            double bestDist = double.PositiveInfinity;
            for (int c = 0; c < numSids; c++)
            {
                if (chipW[c] == 0.0)
                {
                    bestChip = c;
                    break;
                }
                double cMu = chipLogCSum[c] / chipW[c];
                double dist = Math.Abs(g.LogC - cMu);
                if (dist < bestDist - 1e-9 || (Math.Abs(dist - bestDist) <= 1e-9 && chipW[c] < chipW[bestChip]))
                {
                    bestDist = dist;
                    bestChip = c;
                }
            }
            PlaceGroup(g, bestChip < 0 ? 0 : bestChip);
        }

        return result;
    }

    private static (double Var, double Share) SegmentVariance(
        IReadOnlyList<(double LogC, double W)> items,
        int start,
        int end,
        double totalW)
    {
        double ws = 0.0;
        double sumWC = 0.0;
        for (int i = start; i < end; i++)
        {
            ws += items[i].W;
            sumWC += items[i].W * items[i].LogC;
        }
        double mu = sumWC / Math.Max(1e-9, ws);
        double var = 0.0;
        for (int i = start; i < end; i++)
        {
            double d = items[i].LogC - mu;
            var += items[i].W * d * d;
        }
        return (var, ws / Math.Max(1e-9, totalW));
    }

    private static int Best2MeansSplit(IReadOnlyList<(double LogC, double W)> items, double minShare)
    {
        double totalW = items.Sum(x => x.W);
        int? bestK = null;
        double bestCost = double.PositiveInfinity;

        for (int k = 1; k < items.Count; k++)
        {
            var (v0, s0) = SegmentVariance(items, 0, k, totalW);
            var (v1, s1) = SegmentVariance(items, k, items.Count, totalW);
            if (s0 >= minShare && s1 >= minShare)
            {
                double cost = v0 + v1;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestK = k;
                }
            }
        }

        if (bestK is null)
        {
            for (int k = 1; k < items.Count; k++)
            {
                var (v0, _) = SegmentVariance(items, 0, k, totalW);
                var (v1, _) = SegmentVariance(items, k, items.Count, totalW);
                double cost = v0 + v1;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestK = k;
                }
            }
        }

        return bestK ?? Math.Max(1, items.Count / 2);
    }

    private static (int K1, int K2) Best3MeansSplit(IReadOnlyList<(double LogC, double W)> items, double minShare)
    {
        double totalW = items.Sum(x => x.W);
        (int K1, int K2)? bestPair = null;
        double bestCost = double.PositiveInfinity;

        for (int k1 = 1; k1 < items.Count - 1; k1++)
        {
            var (v0, s0) = SegmentVariance(items, 0, k1, totalW);
            if (s0 < minShare)
                continue;
            for (int k2 = k1 + 1; k2 < items.Count; k2++)
            {
                var (v1, s1) = SegmentVariance(items, k1, k2, totalW);
                var (v2, s2) = SegmentVariance(items, k2, items.Count, totalW);
                if (s1 >= minShare && s2 >= minShare)
                {
                    double cost = v0 + v1 + v2;
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestPair = (k1, k2);
                    }
                }
            }
        }

        if (bestPair is null)
        {
            for (int k1 = 1; k1 < items.Count - 1; k1++)
            {
                var (v0, _) = SegmentVariance(items, 0, k1, totalW);
                for (int k2 = k1 + 1; k2 < items.Count; k2++)
                {
                    var (v1, _) = SegmentVariance(items, k1, k2, totalW);
                    var (v2, _) = SegmentVariance(items, k2, items.Count, totalW);
                    double cost = v0 + v1 + v2;
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestPair = (k1, k2);
                    }
                }
            }
        }

        return bestPair ?? (1, Math.Max(2, items.Count - 1));
    }
}
