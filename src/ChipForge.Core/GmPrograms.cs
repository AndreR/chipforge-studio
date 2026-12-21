namespace ChipForge.Core;

public static class GmPrograms
{
    public const int PercTimpani = 128;
    public const int PercSnare = 129;
    public const int PercCymbal = 130;
    public const int PercHighBell = 131;
    public const int PercWoodblock = 132;
    public const int PercShaker = 133;
    public const int PercTambourine = 134;

    public const double PalFps = 985248.0 / 19656.0;
    public const double NtscFps = 1022727.0 / 17095.0;
    public const int BaseInstCount = 71;

    public static readonly HashSet<int> PercussionTransientInsts = [21, 23, 28, 42, 46, 47, 54, 55, 64, 67, 69];
    public static readonly HashSet<int> UnpitchedPercInsts = [23, 28, 46, 47, 55, 64, 67];
    public static readonly HashSet<int> NonTransposableClassicInsts =
    [
        21, 22, 23, 28, 35, 36, 37, 38, 42, 46, 47, 48, 49, 54, 55, 58, 64, 67, 69, 70, 71
    ];
    public static readonly int[] StandardDurBins = [1, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64];

    public static readonly HashSet<int> Pianos = [0, 1, 2];
    public static readonly HashSet<int> Honky = [3];
    public static readonly HashSet<int> Virginal = [4, 5, 6, 7];
    public static readonly HashSet<int> Bells = [8, 9, 10, 11, 12, 13, 14, 98, 112, 113, 114];
    public static readonly HashSet<int> Dulcimer = [15];
    public static readonly HashSet<int> Organs = [16, 17, 18, 19, 88, 93];
    public static readonly HashSet<int> Krummhorn = [20];
    public static readonly HashSet<int> Accordion = [21, 22, 23];
    public static readonly HashSet<int> Lutes = [24, 25, 26, 27, 107];
    public static readonly HashSet<int> Psaltery = [28, 29, 30, 31, 104, 105, 106, 108];
    public static readonly HashSet<int> BassLute = [32, 33, 34, 35];
    public static readonly HashSet<int> Pizzicato = [36, 37, 38, 39, 45];
    public static readonly HashSet<int> Violins = [40, 48, 49, 92];
    public static readonly HashSet<int> Gambas = [41, 44, 50, 51, 80, 84, 89, 90, 94, 95];
    public static readonly HashSet<int> Cellos = [42, 43, 87];
    public static readonly HashSet<int> Harps = [46, 96, 97, 99, 100, 101, 102, 103];
    public static readonly HashSet<int> Timpani = [47, 116, 117, PercTimpani];
    public static readonly HashSet<int> Choirs = [52, 53, 54, 91];
    public static readonly HashSet<int> Cornetts = [55, 56, 59, 61, 62, 63, 86];
    public static readonly HashSet<int> Sackbuts = [57, 60];
    public static readonly HashSet<int> Dulzian = [58, 66, 67, 70];
    public static readonly HashSet<int> Shawms = [64, 65, 68, 69, 81];
    public static readonly HashSet<int> Chalumeau = [71, 85];
    public static readonly HashSet<int> Flutes = [72, 73, 74, 75, 76, 77, 78, 82, 83];
    public static readonly HashSet<int> Ocarina = [79];
    public static readonly HashSet<int> HighBells = [PercHighBell];
    public static readonly HashSet<int> RingModBellProgs = [8, 9, 14, 112, 113, 114, PercHighBell];
    public static readonly HashSet<int> Bagpipes = [109, 111];
    public static readonly HashSet<int> HurdyGurdy = [110];
    public static readonly HashSet<int> Tambourine = [118, PercTambourine, PercSnare, PercCymbal];
    public static readonly HashSet<int> Woodblock = [115, PercWoodblock];
    public static readonly HashSet<int> Shaker = [119, PercShaker];

    public static readonly HashSet<int> AllPercProgs =
    [
        ..Timpani, ..Tambourine, ..Woodblock, ..Shaker, ..HighBells
    ];

    public static readonly HashSet<int> BassRoleProgs =
    [
        ..BassLute, 36, 37, 38, 39, 42, 43, 58, 70
    ];
}
