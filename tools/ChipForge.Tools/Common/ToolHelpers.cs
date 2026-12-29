using System.Buffers;
using System.Text;

namespace ChipForge.Tools.Common;

/// <summary>
/// Shared formatting and summary math helpers for <c>ChipForge.Tools</c> commands.
/// </summary>
public static class ToolHelpers
{
    private static readonly SearchValues<char> s_invalidFileNameChars =
        SearchValues.Create([.. Path.GetInvalidFileNameChars(), ' ']);

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name) || !name.AsSpan().ContainsAny(s_invalidFileNameChars))
            return name;

        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(s_invalidFileNameChars.Contains(c) ? '_' : c);
        return sb.ToString();
    }

    public static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + ".";

    public static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(x => x).ToArray();
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1 ? sorted[mid] : 0.5 * (sorted[mid - 1] + sorted[mid]);
    }
}
