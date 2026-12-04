using System.Globalization;

namespace ChipForge.Tools.Common;

/// <summary>
/// Parses <c>coverage_matrix.csv</c> (128 GM programs x 71 static instruments)
/// to resolve the best-matching static instrument per GM program.
/// </summary>
public static class CoverageMatrix
{
    public static Dictionary<int, (int InstId, float Loss)> LoadBestStaticPerProgram(string csvPath, int expectedInstCount = 71)
    {
        if (!File.Exists(csvPath))
            throw new FileNotFoundException($"Coverage matrix CSV not found: '{csvPath}'", csvPath);

        using var sr = new StreamReader(csvPath);
        string? headerLine = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine))
            throw new InvalidDataException($"Coverage matrix CSV is empty: '{csvPath}'");

        var headers = ParseCsvLine(headerLine);
        int progCol = -1;
        var instCols = new List<(int ColIdx, int InstId)>();
        for (int c = 0; c < headers.Count; c++)
        {
            string h = headers[c].Trim();
            if (string.Equals(h, "program", StringComparison.OrdinalIgnoreCase))
            {
                progCol = c;
            }
            else if (int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out int instId)
                     && instId >= 1 && instId <= expectedInstCount)
            {
                instCols.Add((c, instId));
            }
        }

        if (progCol < 0 || instCols.Count == 0)
            throw new InvalidDataException($"Invalid coverage_matrix.csv header in '{csvPath}'");

        var result = new Dictionary<int, (int InstId, float Loss)>();
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var cells = ParseCsvLine(line);
            if (progCol >= cells.Count || !int.TryParse(cells[progCol], NumberStyles.Integer, CultureInfo.InvariantCulture, out int prog))
                continue;

            int bestId = -1;
            float bestLoss = float.PositiveInfinity;
            foreach (var (colIdx, instId) in instCols)
            {
                if (colIdx >= cells.Count)
                    continue;
                if (float.TryParse(cells[colIdx], NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                    && float.IsFinite(v)
                    && v < bestLoss)
                {
                    bestLoss = v;
                    bestId = instId;
                }
            }

            if (bestId > 0)
                result[prog] = (bestId, bestLoss);
        }

        return result;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        int i = 0;
        while (i <= line.Length)
        {
            if (i == line.Length)
            {
                fields.Add("");
                break;
            }
            if (line[i] == '"')
            {
                i++;
                int start = i;
                var sb = new System.Text.StringBuilder();
                while (i < line.Length)
                {
                    if (line[i] == '"')
                    {
                        sb.Append(line, start, i - start);
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            start = i;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                if (i == line.Length && start <= line.Length)
                    sb.Append(line, start, line.Length - start);
                fields.Add(sb.ToString());
                if (i < line.Length && line[i] == ',')
                    i++;
                else
                    break;
            }
            else
            {
                int comma = line.IndexOf(',', i);
                if (comma < 0)
                {
                    fields.Add(line[i..]);
                    break;
                }
                fields.Add(line[i..comma]);
                i = comma + 1;
            }
        }
        return fields;
    }
}
