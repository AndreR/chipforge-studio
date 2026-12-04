namespace ChipForge.Core;

/// <summary>
/// Python-compatible arithmetic helpers so discrete pitch, modulo, rounding,
/// and division operations match the Python reference implementation bit-for-bit.
/// </summary>
public static class MusicMath
{
    /// <summary>
    /// Python-style modulo where the result always has the sign of the divisor m (&gt; 0).
    /// E.g., Mod(-1, 12) == 11 (unlike C# % where -1 % 12 == -1).
    /// </summary>
    public static int Mod(int a, int m)
    {
        int r = a % m;
        return r < 0 ? r + m : r;
    }

    /// <summary>
    /// Python-style floor division (a // b) rounding toward negative infinity.
    /// </summary>
    public static int FloorDiv(int a, int b)
    {
        int q = a / b;
        int r = a % b;
        if (r != 0 && ((r < 0) != (b < 0)))
            q--;
        return q;
    }

    /// <summary>
    /// Python round(x) uses round-half-to-even (Banker's rounding).
    /// </summary>
    public static int RoundToInt(double x) => (int)Math.Round(x, MidpointRounding.ToEven);

    public static double Round(double x, int digits) => Math.Round(x, digits, MidpointRounding.ToEven);

    public static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

    public static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
}
