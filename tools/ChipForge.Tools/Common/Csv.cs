using System.Globalization;
using System.Text;

namespace ChipForge.Tools.Common;

/// <summary>
/// RFC-4180 CSV writer using invariant culture formatting.
/// </summary>
public static class Csv
{
    public static void Write(string path, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<object?>> rows)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var sw = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        sw.WriteLine(string.Join(",", headers.Select(Escape)));
        foreach (var row in rows)
        {
            sw.WriteLine(string.Join(",", row.Select(FormatCell)));
        }
    }

    private static string FormatCell(object? value) => value switch
    {
        null => "",
        float f => Escape(f.ToString("G9", CultureInfo.InvariantCulture)),
        double d => Escape(d.ToString("G12", CultureInfo.InvariantCulture)),
        IFormattable fmt => Escape(fmt.ToString(null, CultureInfo.InvariantCulture)),
        _ => Escape(value.ToString() ?? ""),
    };

    private static string Escape(string s)
    {
        if (s.IndexOfAny([',', '"', '\r', '\n']) < 0)
            return s;
        return "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}
