using System.Globalization;
using System.Text;
using ChipForge.Core;
using ChipForge.Core.Autotune;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Decodes genomes from a gm-bank JSON file, exports each through <see cref="TableEmitter"/> /
/// <see cref="GenomeTables"/>, reads back via <see cref="GenomeTables.ReadGenome"/>, and reports
/// max native render sample difference per cell.
/// </summary>
public static class RoundtripCommand
{
    public sealed record RoundtripCellReport(
        int Program,
        string ProgramName,
        string Reg,
        string Dur,
        bool Approximate,
        float MaxDiff);

    public sealed record RoundtripReport(
        string BankPath,
        string Model,
        uint SampleRate,
        int CellCount,
        int ApproxCount,
        int FailCount,
        float MaxDiffOverall,
        List<RoundtripCellReport> Cells);

    public static int Run(string[] args)
    {
        var ap = ArgParser.Parse(args);
        string? bankPath = ap.GetString("bank");
        if (string.IsNullOrWhiteSpace(bankPath))
        {
            Console.Error.WriteLine("Error: --bank <gm_bank_*.json> is required.");
            return 1;
        }
        if (!File.Exists(bankPath))
        {
            Console.Error.WriteLine($"Error: Bank file not found: '{bankPath}'");
            return 1;
        }

        GmBankCommand.GmBankFile? bank = ReadBankWithRetry(bankPath);
        if (bank is null)
        {
            Console.Error.WriteLine($"Error: Could not parse bank JSON: '{bankPath}'");
            return 1;
        }

        SidChipModel sidModel = OptionEnumExtensions.ParseSidChipModel(ap.GetString("model", bank.Metadata.Model) ?? "8580");
        bool is6581 = DualSid.Is6581(sidModel);
        string modelNorm = sidModel.ToCliString();
        uint sampleRate = (uint)Math.Max(8000, ap.GetInt("rate", (int)bank.Metadata.SampleRate));
        int[]? overridePitches = ap.GetString("pitches") is { Length: > 0 } pStr
            ? pStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray()
            : null;
        float[] gates = ap.GetString("gates") is { Length: > 0 } gStr
            ? gStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => float.Parse(s, CultureInfo.InvariantCulture)).ToArray()
            : [0.18f, 0.70f];

        string? outPath = ap.GetString("out");

        Console.WriteLine($"[roundtrip] Bank={bankPath} | Cells={bank.Cells.Count} | Model={modelNorm} | Rate={sampleRate} Hz");

        var cellReports = new List<RoundtripCellReport>(bank.Cells.Count);
        float maxOverall = 0.0f;
        int approxCount = 0;
        int failCount = 0;
        var emptyFilter = new NativeFilterSpec();

        float cellMaxDiff = 0.0f;
        foreach (var cell in bank.Cells)
        {
            int[] pitches = overridePitches ?? (cell.Pitches is { Length: > 0 } ? cell.Pitches : [48, 60, 72]);

            (bool approxDry, float diffDry) = VerifyVariant(
                $"p{cell.Program}_{cell.Reg}_{cell.Dur}",
                GenomeCodec.FromDto(cell.Genome),
                emptyFilter,
                voicesMode: 1,
                preserveRingModRatio: false,
                pitches,
                gates,
                sampleRate,
                is6581);

            bool cellApprox = approxDry;
            cellMaxDiff = diffDry;

            if (cell.FilteredGenome is { } fg && cell.PreferredFilter is { } pf)
            {
                (bool aF, float dF) = VerifyVariant(
                    $"p{cell.Program}_{cell.Reg}_{cell.Dur}_f",
                    GenomeCodec.FromDto(fg),
                    FilterCodec.FromDto(pf),
                    voicesMode: 1,
                    preserveRingModRatio: false,
                    pitches,
                    gates,
                    sampleRate,
                    is6581);
                cellApprox |= aF;
                if (dF > cellMaxDiff) cellMaxDiff = dF;
            }
            if (cell.Variant2v is { } v2)
            {
                (bool a2, float d2) = VerifyVariant(
                    $"p{cell.Program}_{cell.Reg}_{cell.Dur}_2v",
                    GenomeCodec.FromDto(v2.Genome),
                    v2.Filter is { } f2 ? FilterCodec.FromDto(f2) : emptyFilter,
                    voicesMode: v2.IsRingmod ? 1 : 2,
                    preserveRingModRatio: v2.IsRingmod,
                    pitches,
                    gates,
                    sampleRate,
                    is6581);
                cellApprox |= a2;
                if (d2 > cellMaxDiff) cellMaxDiff = d2;
            }
            if (cell.Variant3v is { } v3)
            {
                (bool a3, float d3) = VerifyVariant(
                    $"p{cell.Program}_{cell.Reg}_{cell.Dur}_3v",
                    GenomeCodec.FromDto(v3.Genome),
                    v3.Filter is { } f3 ? FilterCodec.FromDto(f3) : emptyFilter,
                    voicesMode: 3,
                    preserveRingModRatio: false,
                    pitches,
                    gates,
                    sampleRate,
                    is6581);
                cellApprox |= a3;
                if (d3 > cellMaxDiff) cellMaxDiff = d3;
            }

            if (cellApprox)
                approxCount++;
            if (cellMaxDiff > maxOverall)
                maxOverall = cellMaxDiff;
            if (cellMaxDiff >= 1e-4f || cellApprox)
                failCount++;

            cellReports.Add(new RoundtripCellReport(
                cell.Program, cell.ProgramName, cell.Reg, cell.Dur, cellApprox, cellMaxDiff));

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  prog={0,3} ({1,-20}) {2,-4} {3,-5} approx={4,-5} maxDiff={5:G6}",
                cell.Program, cell.ProgramName.Length > 20 ? cell.ProgramName[..20] : cell.ProgramName,
                cell.Reg, cell.Dur, cellApprox, cellMaxDiff));
        }
        _ = cellMaxDiff;

        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
            "[roundtrip] Summary: cells={0}, approx={1}, fail(>=1e-4 or approx)={2}, maxDiffOverall={3:G6}",
            cellReports.Count, approxCount, failCount, maxOverall));

        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var report = new RoundtripReport(
                bankPath, modelNorm, sampleRate, cellReports.Count, approxCount, failCount, maxOverall, cellReports);
            Json.WriteFileAtomic(outPath, report);
            Console.WriteLine($"[roundtrip] Report written to {outPath}");
        }

        return failCount == 0 ? 0 : 2;
    }

    private static (bool Approx, float MaxDiff) VerifyVariant(
        string name,
        NativeSidGenome gOrig,
        NativeFilterSpec fOrig,
        int voicesMode,
        bool preserveRingModRatio,
        int[] pitches,
        float[] gates,
        uint sampleRate,
        bool is6581)
    {
        var instruments = new List<InstrumentDef>();
        var tables = new SongTables();
        var emitter = new TableEmitter(tables);

        int? instId = GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in gOrig, name,
            perNoteFilter: fOrig.FiltEnabled != 0 ? fOrig : null,
            is6581: is6581,
            forcePulseTable: voicesMode >= 2);
        if (instId is null)
            throw new InvalidOperationException($"ExportGenomeAsInstrument returned null for {name}");

        var ins = instruments[instId.Value - 1];
        var (gRt, fRt, approx) = GenomeTables.ReadGenome(ins, tables, multispeed: 1);
        if (preserveRingModRatio)
            gRt.RingModRatio = gOrig.RingModRatio;

        float maxDiff = 0.0f;
        foreach (int pitch in pitches)
        {
            foreach (float gate in gates)
            {
                float[] wavOrig = Synth.Render(gOrig, fOrig, pitch, gate, 1.0f, sampleRate, is6581, multispeed: 1, voicesMode: voicesMode);
                float[] wavRt = Synth.Render(gRt, fRt, pitch, gate, 1.0f, sampleRate, is6581, multispeed: 1, voicesMode: voicesMode);
                int n = Math.Min(wavOrig.Length, wavRt.Length);
                float d = Math.Abs(wavOrig.Length - wavRt.Length) > 0 ? 1.0f : 0.0f;
                for (int i = 0; i < n; i++)
                {
                    float diff = Math.Abs(wavOrig[i] - wavRt[i]);
                    if (diff > d)
                        d = diff;
                }
                if (d > maxDiff)
                    maxDiff = d;
            }
        }
        return (approx, maxDiff);
    }

    private static GmBankCommand.GmBankFile? ReadBankWithRetry(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string text = sr.ReadToEnd();
                return System.Text.Json.JsonSerializer.Deserialize<GmBankCommand.GmBankFile>(text, Json.DefaultOptions);
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
        }
        return null;
    }
}
