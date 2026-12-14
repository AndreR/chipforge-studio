using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChipForge.Gui.Tests.Headless;

public sealed partial class LocaleParityTests
{
    private static readonly string[] ExpectedLanguages =
        ["de", "en", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv"];

    [GeneratedRegex(@"\{(\d+)(?:[:][^}]*)?\}", RegexOptions.Compiled)]
    private static partial Regex PlaceholderRegex();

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

    [Fact]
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
            foreach (var art in articles.EnumerateArray())
            {
                string id = art.GetProperty("id").GetString() ?? "";
                Assert.False(string.IsNullOrWhiteSpace(id), $"Blank article id in Help/{lang}.json");
                Assert.False(string.IsNullOrWhiteSpace(art.GetProperty("title").GetString()), $"Blank title for '{id}' in Help/{lang}.json");
                ids.Add(id);
            }
            articleIdsByLang[lang] = ids;
        }

        var enIds = articleIdsByLang["en"];
        foreach (string lang in ExpectedLanguages)
        {
            if (lang == "en") continue;
            Assert.True(enIds.SequenceEqual(articleIdsByLang[lang]),
                $"Help/{lang}.json article ids [{string.Join(",", articleIdsByLang[lang])}] do not match Help/en.json [{string.Join(",", enIds)}].");
        }
    }
}
