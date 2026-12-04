using System.Globalization;

namespace ChipForge.Tools.Common;

/// <summary>
/// Parses <c>coverage_matrix.csv</c> (128 GM programs x 71 static instruments)
/// to resolve the best-matching static instrument per GM program.
/// </summary>
public static class CoverageMatrix
{
    public static Dictionary<int, (int InstId, float Loss)> LoadBestStaticPerProgram(string csvPath, int expectedInstCount = 71)
        => ChipForge.Core.SidFont.SidFontBuilderService.LoadBestStaticPerProgram(csvPath, expectedInstCount);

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
