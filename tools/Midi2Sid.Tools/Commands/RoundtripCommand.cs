using System.Globalization;
using System.Text;
using Midi2Sid.Core;
using Midi2Sid.Core.Autotune;
using Midi2Sid.Tools.Common;

namespace Midi2Sid.Tools.Commands;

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

        string modelArg = ap.GetString("model", bank.Metadata.Model) ?? "8580";
        bool is6581 = string.Equals(modelArg, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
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

        foreach (var cell in bank.Cells)
        {
            var gOrig = GenomeCodec.FromDto(cell.Genome);
            var instruments = new List<InstrumentDef>();
            var tables = new SongTables();
            var emitter = new TableEmitter(tables);

            int? instId = GenomeTables.ExportGenomeAsInstrument(
                instruments, tables, emitter, in gOrig, $"p{cell.Program}_{cell.Reg}_{cell.Dur}");
            if (instId is null)
                throw new InvalidOperationException($"ExportGenomeAsInstrument returned null for prog={cell.Program}");

            var ins = instruments[instId.Value - 1];
            var (gRt, fRt, approx) = GenomeTables.ReadGenome(ins, tables, multispeed: 1);
            if (approx)
                approxCount++;

            int[] pitches = overridePitches ?? (cell.Pitches is { Length: > 0 } ? cell.Pitches : [48, 60, 72]);
            float cellMaxDiff = 0.0f;
            foreach (int pitch in pitches)
            {
                foreach (float gate in gates)
                {
                    float[] wavOrig = Synth.Render(gOrig, emptyFilter, pitch, gate, 1.0f, sampleRate, is6581, multispeed: 1);
                    float[] wavRt = Synth.Render(gRt, fRt, pitch, gate, 1.0f, sampleRate, is6581, multispeed: 1);
                    int n = Math.Min(wavOrig.Length, wavRt.Length);
                    float d = Math.Abs(wavOrig.Length - wavRt.Length) > 0 ? 1.0f : 0.0f;
                    for (int i = 0; i < n; i++)
                    {
                        float diff = Math.Abs(wavOrig[i] - wavRt[i]);
                        if (diff > d)
                            d = diff;
                    }
                    if (d > cellMaxDiff)
                        cellMaxDiff = d;
                }
            }

            if (cellMaxDiff > maxOverall)
                maxOverall = cellMaxDiff;
            if (cellMaxDiff >= 1e-4f || approx)
                failCount++;

            cellReports.Add(new RoundtripCellReport(
                cell.Program, cell.ProgramName, cell.Reg, cell.Dur, approx, cellMaxDiff));

            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "  prog={0,3} ({1,-20}) {2,-4} {3,-5} approx={4,-5} maxDiff={5:G6}",
                cell.Program, cell.ProgramName.Length > 20 ? cell.ProgramName[..20] : cell.ProgramName,
                cell.Reg, cell.Dur, approx, cellMaxDiff));
        }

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
