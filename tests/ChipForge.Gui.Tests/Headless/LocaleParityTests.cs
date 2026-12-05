using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace ChipForge.Gui.Tests.Headless;

public class LocaleParityTests
{
    [Fact]
    public void AllLocales_LoadInLocInstance_AndContainAllEnglishKeys()
    {
        string localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        Assert.True(Directory.Exists(localesDir), $"Locales directory missing: {localesDir}");

        string enPath = Path.Combine(localesDir, "en.json");
        Assert.True(File.Exists(enPath), "en.json missing");
        var enDict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(enPath))!;
        Assert.True(enDict.Count > 800);

        string[] expectedLangs = ["de", "en", "es", "fi", "fr", "hu", "it", "nl", "pl", "sv"];
        foreach (string lang in expectedLangs)
        {
            Assert.Contains(lang, Loc.Instance.AvailableLanguages, StringComparer.OrdinalIgnoreCase);

            string p = Path.Combine(localesDir, $"{lang}.json");
            Assert.True(File.Exists(p), $"Missing locale file: {p}");
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p))!;
            var missing = enDict.Keys.Where(k => !dict.ContainsKey(k)).ToList();
            Assert.True(missing.Count == 0, $"{lang}.json missing keys: {string.Join(", ", missing)}");
        }
    }
}
