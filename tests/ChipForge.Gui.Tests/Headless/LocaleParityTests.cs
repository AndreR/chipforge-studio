using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Headless.XUnit;
using ChipForge.Gui.Shell;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Tests.Headless;

[Collection("PreviewAudioService")]
public sealed partial class LocaleParityTests
{
    private static readonly string[] ExpectedLanguages =
        ["de", "en", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv"];

    [GeneratedRegex(@"\{(\d+)(?:[:][^}]*)?\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

    [GeneratedRegex(@"\{l:T\s+([A-Za-z0-9_]+)\}", RegexOptions.Compiled)]
    private static partial Regex XamlLocKeyRegex();

    [GeneratedRegex(@"Loc\.(?:Instance\[""([^""]+)""\]|Format\(""([^""]+)"")", RegexOptions.Compiled)]
    private static partial Regex CsLocKeyRegex();

    [GeneratedRegex(@"(?:\$?""|@"")[^""\r\n]*(?:[äöüßÄÖÜ]|\b(?:Fertig|Fehler|Warteschlange|Spur|Spuren|Stimme|Stimmen|Bereit|verbessert|Klicken|Leerlauf|Violett|Variante|Gruppe|Manuell|Zeichnen|Wählen|Suchen|Laden|Speichern|Zurück|Abbrechen|Auswahl|Übersprungen)\b)[^""\r\n]*""", RegexOptions.Compiled)]
    private static partial Regex HardcodedGermanLiteralRegex();

    [GeneratedRegex(@"\b(?:Text|Content|Header|PlaceholderText|ToolTip\.Tip|Title)\s*=\s*""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex AxamlUiAttrRegex();

    [GeneratedRegex(@"<(TextBlock|Button|Label|ComboBoxItem|ToggleButton|RadioButton|CheckBox|MenuItem)\b[^>]*>([^<>{}]+)</\1>", RegexOptions.Compiled)]
    private static partial Regex AxamlInnerTextRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex XmlCommentRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^v\d+\.\d+\.\d+(?:-[A-Za-z0-9.]+)?$", RegexOptions.Compiled)]
    private static partial Regex VersionLiteralRegex();

    [GeneratedRegex(@"[A-Za-z]", RegexOptions.Compiled)]
    private static partial Regex ContainsAsciiLetterRegex();

    private static string FindGuiRootDir() => Path.GetDirectoryName(FindLocalesDir())!;

    private static IEnumerable<string> EnumerateGuiSourceFiles(string guiRoot, string extension) =>
        Directory.EnumerateFiles(guiRoot, $"*{extension}", SearchOption.AllDirectories)
            .Where(p =>
            {
                string rel = Path.GetRelativePath(guiRoot, p);
                var parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return !parts.Contains("bin", StringComparer.OrdinalIgnoreCase)
                    && !parts.Contains("obj", StringComparer.OrdinalIgnoreCase)
                    && !parts.Contains("Locales", StringComparer.OrdinalIgnoreCase);
            });

    private static string FindLocalesDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string cand = Path.Combine(dir, "src", "ChipForge.Gui", "Locales");
            if (Directory.Exists(cand))
                return cand;
            string? parent = Path.GetDirectoryName(dir);
            if (parent == dir) break;
            dir = parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/ChipForge.Gui/Locales from test base directory.");
    }

    [AvaloniaFact]
    public void AllTenLocaleFiles_HaveIdenticalKeys_ValidNonEmptyStrings_AndMatchingPlaceholders()
    {
        string localesDir = FindLocalesDir();
        string outputLocalesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        Assert.True(Directory.Exists(outputLocalesDir), $"Build output Locales directory missing: {outputLocalesDir}");

        var dicts = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        foreach (string lang in ExpectedLanguages)
        {
            string outputPath = Path.Combine(outputLocalesDir, $"{lang}.json");
            Assert.True(File.Exists(outputPath), $"Missing copied locale file in build output: {outputPath}");
            Assert.Contains(lang, Loc.Instance.AvailableLanguages, StringComparer.OrdinalIgnoreCase);

            string path = Path.Combine(localesDir, $"{lang}.json");
            Assert.True(File.Exists(path), $"Missing locale file: {path}");

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                Assert.True(map.TryAdd(prop.Name, prop.Value.GetString() ?? ""),
                    $"Duplicate key '{prop.Name}' in {lang}.json");
                Assert.False(string.IsNullOrWhiteSpace(map[prop.Name]),
                    $"Empty translation value for '{prop.Name}' in {lang}.json");
            }
            dicts[lang] = map;
        }

        Assert.Equal(ExpectedLanguages.Length, Loc.Instance.AvailableLanguages.Count);
        var en = dicts["en"];
        Assert.True(en.Count > 800, $"Expected > 800 locale keys in en.json, got {en.Count}");
        foreach (string lang in ExpectedLanguages)
        {
            if (lang == "en") continue;
            var cur = dicts[lang];

            var missing = en.Keys.Except(cur.Keys, StringComparer.Ordinal).ToList();
            var extra = cur.Keys.Except(en.Keys, StringComparer.Ordinal).ToList();
            Assert.True(missing.Count == 0, $"{lang}.json is missing keys from en.json: {string.Join(", ", missing)}");
            Assert.True(extra.Count == 0, $"{lang}.json has extra keys not in en.json: {string.Join(", ", extra)}");

            foreach (var (key, enVal) in en)
            {
                var enPlaceholders = PlaceholderRegex().Matches(enVal).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
                var curPlaceholders = PlaceholderRegex().Matches(cur[key]).Select(m => m.Groups[1].Value).Distinct().OrderBy(x => x).ToArray();
                Assert.True(enPlaceholders.SequenceEqual(curPlaceholders),
                    $"Placeholder mismatch for key '{key}' in {lang}.json: expected [{string.Join(",", enPlaceholders)}], got [{string.Join(",", curPlaceholders)}]");
            }
        }

        string prevLang = Loc.Instance.CurrentLanguage;
        try
        {
            foreach (string lang in ExpectedLanguages)
            {
                Loc.Instance.SetLanguage(lang);
                Assert.Equal(lang, Loc.Instance.CurrentLanguage);
                foreach (var (key, expected) in dicts[lang])
                    Assert.Equal(expected, Loc.Instance[key]);
            }
        }
        finally
        {
            Loc.Instance.SetLanguage(prevLang);
        }
    }

    [Fact]
    public void AllTenHelpLocaleFiles_ExistAndMatchArticleIds()
    {
        string helpDir = Path.Combine(FindLocalesDir(), "Help");
        Assert.True(Directory.Exists(helpDir), $"Missing Help locales dir: {helpDir}");

        var articleIdsByLang = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string lang in ExpectedLanguages)
        {
            string path = Path.Combine(helpDir, $"{lang}.json");
            Assert.True(File.Exists(path), $"Missing Help locale file: {path}");

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            Assert.True(doc.RootElement.TryGetProperty("articles", out var articles) && articles.ValueKind == JsonValueKind.Array,
                $"Help/{lang}.json must contain an 'articles' array.");

            var ids = new List<string>();
            var jsonTitles = new List<string>();
            var jsonWorkspaces = new List<string?>();
            foreach (var art in articles.EnumerateArray())
            {
                string id = art.GetProperty("id").GetString() ?? "";
                string title = art.GetProperty("title").GetString() ?? "";
                Assert.False(string.IsNullOrWhiteSpace(id), $"Blank article id in Help/{lang}.json");
                Assert.False(string.IsNullOrWhiteSpace(title), $"Blank title for '{id}' in Help/{lang}.json");
                ids.Add(id);
                jsonTitles.Add(title);
                string? wsRaw = art.TryGetProperty("workspace", out var wsProp) ? wsProp.GetString() : null;
                jsonWorkspaces.Add(wsRaw);
            }
            articleIdsByLang[lang] = ids;

            var catalogArticles = HelpCatalog.GetArticles(lang);
            Assert.Equal(ids.Count, catalogArticles.Count);
            for (int i = 0; i < catalogArticles.Count; i++)
            {
                var catArt = catalogArticles[i];
                Assert.Equal(ids[i], catArt.Id);
                Assert.Equal(jsonTitles[i], catArt.Title);
                Assert.False(string.IsNullOrWhiteSpace(catArt.Subtitle), $"Blank subtitle for '{catArt.Id}' in HelpCatalog({lang})");
                Assert.NotEmpty(catArt.Sections);
                foreach (var sec in catArt.Sections)
                {
                    Assert.False(string.IsNullOrWhiteSpace(sec.Heading), $"Blank section heading in '{catArt.Id}' ({lang})");
                    Assert.False(string.IsNullOrWhiteSpace(sec.Body), $"Blank section body in '{catArt.Id}' ({lang})");
                }

                string? rawWs = jsonWorkspaces[i];
                if (!string.IsNullOrWhiteSpace(rawWs))
                {
                    Assert.True(Enum.TryParse<Workspace>(rawWs, ignoreCase: true, out var expectedWs),
                        $"Invalid workspace '{rawWs}' in Help/{lang}.json article '{catArt.Id}'");
                    Assert.Equal(expectedWs, catArt.RelatedWorkspace);
                }
                else
                {
                    Assert.Null(catArt.RelatedWorkspace);
                }
            }

            foreach (Workspace ws in new[] { Workspace.Project, Workspace.Timeline, Workspace.Tracker, Workspace.Synth, Workspace.SidFont })
            {
                int idx = HelpCatalog.FindDefaultIndexForWorkspace(catalogArticles, ws);
                Assert.Equal(ws, catalogArticles[idx].RelatedWorkspace);
            }
        }

        var enIds = articleIdsByLang["en"];
        foreach (string lang in ExpectedLanguages)
        {
            if (lang == "en") continue;
            Assert.True(enIds.SequenceEqual(articleIdsByLang[lang]),
                $"Help/{lang}.json article ids [{string.Join(",", articleIdsByLang[lang])}] do not match Help/en.json [{string.Join(",", enIds)}].");
        }
    }

    [Fact]
    public void AllTenHelpLocaleFiles_CopiedToOutput_MatchFxAndLayoutHints()
    {
        string helpDir = Path.Combine(AppContext.BaseDirectory, "Locales", "Help");
        Assert.True(Directory.Exists(helpDir), $"Missing output Help locales dir: {helpDir}");

        foreach (string lang in ExpectedLanguages)
        {
            string path = Path.Combine(helpDir, $"{lang}.json");
            Assert.True(File.Exists(path), $"Missing output Help locale file: {path}");

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var articles = doc.RootElement.GetProperty("articles").EnumerateArray().ToList();

            var gt2fx = articles.FirstOrDefault(a => a.GetProperty("id").GetString() == "gt2fx");
            Assert.Equal(JsonValueKind.Object, gt2fx.ValueKind);
            var fxRows = gt2fx.GetProperty("sections")[0].GetProperty("rows").EnumerateArray().ToList();
            var row7 = fxRows.First(r => r.GetProperty("key").GetString() == "7xy");
            var rowB = fxRows.First(r => r.GetProperty("key").GetString() == "Bxy");
            var rowC = fxRows.First(r => r.GetProperty("key").GetString() == "Cxy");
            Assert.Contains("$D404", row7.GetProperty("description").GetString() ?? "", StringComparison.Ordinal);
            Assert.Contains("B00", rowB.GetProperty("description").GetString() ?? "", StringComparison.Ordinal);
            Assert.Contains("$00", rowC.GetProperty("description").GetString() ?? "", StringComparison.Ordinal);

            if (lang == "sv")
                Assert.DoesNotContain("Skift", File.ReadAllText(path), StringComparison.Ordinal);
            if (lang == "fi")
                Assert.DoesNotContain("Vaihto", File.ReadAllText(path), StringComparison.Ordinal);

            var shortcuts = articles.FirstOrDefault(a => a.GetProperty("id").GetString() == "shortcuts");
            Assert.Equal(JsonValueKind.Object, shortcuts.ValueKind);
            var scSections = shortcuts.GetProperty("sections").EnumerateArray().ToList();
            string noteKey = scSections[2].GetProperty("rows")[0].GetProperty("key").GetString() ?? "";
            string jamKey = scSections[3].GetProperty("rows")[0].GetProperty("key").GetString() ?? "";
            if (lang is "de" or "hu")
            {
                Assert.Contains("Y–M", noteKey, StringComparison.Ordinal);
                Assert.Contains("Y–M", jamKey, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("Z–M", noteKey, StringComparison.Ordinal);
                Assert.Contains("Z–M", jamKey, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void AllReferencedLocalizationKeys_ExistInEnglishLocale()
    {
        string localesDir = FindLocalesDir();
        string guiRoot = FindGuiRootDir();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(localesDir, "en.json")));
        var enKeys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var missing = new List<string>();
        foreach (string path in EnumerateGuiSourceFiles(guiRoot, ".axaml"))
        {
            string rel = Path.GetRelativePath(guiRoot, path);
            string text = File.ReadAllText(path);
            foreach (Match m in XamlLocKeyRegex().Matches(text))
            {
                string key = m.Groups[1].Value;
                if (!enKeys.Contains(key))
                    missing.Add($"{rel}: {{l:T {key}}}");
            }
        }

        foreach (string path in EnumerateGuiSourceFiles(guiRoot, ".cs"))
        {
            string rel = Path.GetRelativePath(guiRoot, path);
            string text = File.ReadAllText(path);
            foreach (Match m in CsLocKeyRegex().Matches(text))
            {
                string key = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                if (!enKeys.Contains(key))
                    missing.Add($"{rel}: {key}");
            }
        }

        Assert.True(missing.Count == 0,
            $"Missing localization keys referenced in UI source:\n{string.Join("\n", missing)}");
    }

    [Fact]
    public void GuiSourceFiles_DoNotContainHardcodedGermanUiStrings()
    {
        string guiRoot = FindGuiRootDir();
        var hits = new List<string>();

        foreach (string path in EnumerateGuiSourceFiles(guiRoot, ".cs").Concat(EnumerateGuiSourceFiles(guiRoot, ".axaml")))
        {
            string rel = Path.GetRelativePath(guiRoot, path);
            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("<!--", StringComparison.Ordinal))
                    continue;

                foreach (Match m in HardcodedGermanLiteralRegex().Matches(line))
                {
                    string lit = m.Value;
                    hits.Add($"{rel}:{i + 1}: {lit}");
                }
            }
        }

        Assert.True(hits.Count == 0,
            $"Hardcoded German UI string(s) detected outside Locales/*.json:\n{string.Join("\n", hits)}");
    }

    private static readonly HashSet<string> TechnicalAxamlLiterals = new(StringComparer.Ordinal)
    {
        // Brand / credits / technical stack
        "ChipForge Studio", "reSIDfp 6581/8580", "DSP Engine", ".sidfont v1 · GTS5",
        ".NET 10 · Avalonia 12 · SkiaSharp · Rust DSP", "André Reichelt (von Blankenburg)",
        "© 2026 · MIT License", "Twitch", "https://www.twitch.tv/von_blankenburg",
        // C64 / SID / MIDI / Tracker hardware tokens & short badges
        "$D400", "$D420", "$D440", "SID", "SID 1", "SID 2", "SID 3", "SID 2↔3", "SID FILTER", "SID REG",
        "8580", "6581", "PAL", "NTSC", "MIDI", "1V", "S1", "S2", "S3", "V1", "V2", "V3", "Ext",
        "LP", "BP", "HP", "HEX", "AD", "SR", "PW", "CTRL", "CUT", "RES/FLT", "MODE/VOL", "FREQ",
        "PTBL", "FTBL", "STBL", "PTR", "L", "R", "I/O", "FLT", "DRY", "AL", "AB", "M", "S", "M / S",
        "DR", "POLY", "PEAK", "FPS", "RASTER", "SONG-RAM", "TEMPO", "CLOCK", "SYNC", "PATTERNS",
        "INST", "TABLES", "ORDER PEAK", "VIBRATO", "FirstWave", "GateTimer", "VibDelay",
        "Reloc", "ZX02", "Score", "Metro", "Poly", "Cap", "Auto", "auto", "fixed", "poly", "sep", "all",
        "gt2reloc", "zx02", "vsid", "GoatTracker2", "Ultimate 64 IP", "Auto / PATH",
        "+ SF2", "A/B", "A/B SF2", "▶ SID", "▶ U64", "▶Cur", "Synth ↗", "Synth-Dock", "Loop ▶", "Song ▾", "● Edit",
        "C4", "C3–C5", "LOW C2–B3", "MID C4–B4", "HIGH C5–C7", "HARD", "MID", "SOFT",
        "Short·Ret", "Long·Ret", "Sust·Ret", "Short·Leg", "Long·Leg", "Sust·Leg",
        "1-SID Dry", "1-SID Flt", "2-SID Stereo", "3-SID Stereo",
        "Low", "Mid", "High", "Short", "Long", "Sust", "Soft", "Hard", "Legato",
        "Cross-SID", "2V/3V (1-SID)", "Compact", "Sweep", "Funnel", "Polish", "Multi-V",
        "Estampie", "Pop", "Dm", "C", "Bb", "A", "Am", "F", "G", "Em", "D", "A7",
        "--- BPM", "-∞ dB", "+5 BPM", "-5 BPM", "T001 · $000", "Lo:", " Hi:", "R:", " · V", " (RM ", " Seeds · ★",
        // Video export technical presets
        "1280×720 (HD 720p)", "1920×1080 (Full HD)", "2560×1440 (QHD)", "3840×2160 (4K UHD)",
        "1080×1920 (9:16)", "720×1280 (9:16 HD)", "24 fps", "30 fps", "50 fps (PAL)", "60 fps (NTSC)",
        // Keyboard shortcuts
        "Ctrl+O / Ctrl+S", "F5 / Ctrl+Space", "F11 / Esc", "Ctrl+K / F1", "Ctrl+N", "Ctrl+O", "Ctrl+Shift+O",
        "F5", "Esc", "Space", "Ctrl+K", "Ctrl+H", "Ctrl+F5", "F6 / F7", "F8", "Ctrl+L", "F9 / F10",
        "Alt+1..9", "Shift+Esc", "Alt+Space", "Tab / Sh+Tab", "Ctrl+A", "Ctrl+C/X/V", "Ctrl+Shift+V",
        "Ctrl+F", "Ctrl+I", "Alt+↑/↓ / Sh", "1/- · +/= (Shift+0)", "PgUp/Dn · Hm/End", "Enter / Ctrl+R",
        "Ctrl+Z/Y · ,/.", "Ctrl+Shift+E / D"
    };

    [Fact]
    public void AxamlUiAttributes_DoNotLeakUntranslatedUserText()
    {
        string guiRoot = FindGuiRootDir();
        var leaks = new List<string>();

        foreach (string path in EnumerateGuiSourceFiles(guiRoot, ".axaml"))
        {
            string rel = Path.GetRelativePath(guiRoot, path);
            string[] lines = File.ReadAllLines(path);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("<!--", StringComparison.Ordinal))
                    continue;

                foreach (Match m in AxamlUiAttrRegex().Matches(line))
                {
                    string val = m.Groups[1].Value;
                    if (val.StartsWith('{') || !ContainsAsciiLetterRegex().IsMatch(val))
                        continue;
                    if (!TechnicalAxamlLiterals.Contains(val) && !VersionLiteralRegex().IsMatch(val))
                        leaks.Add($"{rel}:{i + 1}: {m.Value}");
                }
            }

            string noComments = XmlCommentRegex().Replace(File.ReadAllText(path), " ");
            string normalized = WhitespaceRegex().Replace(noComments, " ");
            foreach (Match m in AxamlInnerTextRegex().Matches(normalized))
            {
                string inner = m.Groups[2].Value.Trim();
                if (!ContainsAsciiLetterRegex().IsMatch(inner)
                    || TechnicalAxamlLiterals.Contains(inner)
                    || VersionLiteralRegex().IsMatch(inner))
                    continue;
                leaks.Add($"{rel}: <{m.Groups[1].Value}>{inner}</{m.Groups[1].Value}>");
            }
        }

        Assert.True(leaks.Count == 0,
            $"Untranslated AXAML literal(s) detected (use {{l:T Key}} or add technical token to TechnicalAxamlLiterals):\n{string.Join("\n", leaks)}");
    }
}
