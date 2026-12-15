using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;

namespace ChipForge.Gui;

public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _language;
    private readonly Dictionary<string, Dictionary<string, string>> _tables = new(StringComparer.OrdinalIgnoreCase);

    public string CurrentLanguage => _language;

    public CultureInfo CurrentCulture => _language switch
    {
        "de" => CultureInfo.GetCultureInfo("de-DE"),
        "en" => CultureInfo.GetCultureInfo("en-US"),
        "es" => CultureInfo.GetCultureInfo("es-ES"),
        "fi" => CultureInfo.GetCultureInfo("fi-FI"),
        "fr" => CultureInfo.GetCultureInfo("fr-FR"),
        "hu" => CultureInfo.GetCultureInfo("hu-HU"),
        "it" => CultureInfo.GetCultureInfo("it-IT"),
        "nl" => CultureInfo.GetCultureInfo("nl-NL"),
        "pl" => CultureInfo.GetCultureInfo("pl-PL"),
        "sv" => CultureInfo.GetCultureInfo("sv-SE"),
        _ => CultureInfo.InvariantCulture,
    };

    public string this[string key]
    {
        get
        {
            if (_tables.TryGetValue(_language, out var dict) && dict.TryGetValue(key, out var val))
                return val;
            if (_tables.TryGetValue("en", out var enDict) && enDict.TryGetValue(key, out var enVal))
                return enVal;
            return key;
        }
    }

    public static string Format(string key, params object[] args)
        => string.Format(Instance.CurrentCulture, Instance[key], args);

    private Loc()
    {
        LoadEmbeddedFallbackEn();
        LoadExternalLocales();

        // Auto-detect OS UI language on startup
        string sysLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        _language = _tables.ContainsKey(sysLang) ? sysLang : "en";
    }

    public IReadOnlyList<string> AvailableLanguages => [.. _tables.Keys];

    public void SetLanguage(string? lang)
    {
        string normalized = string.IsNullOrWhiteSpace(lang) ? "en" : lang.Trim().ToLowerInvariant();
        if (!_tables.ContainsKey(normalized))
            normalized = "en";
        if (string.Equals(_language, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        _language = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentCulture)));
    }

    private void LoadEmbeddedFallbackEn()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("ChipForge.Gui.Locales.en.json");
        if (stream is null) return;
        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        if (parsed is not null)
            _tables["en"] = new Dictionary<string, string>(parsed, StringComparer.Ordinal);
    }

    private void LoadExternalLocales()
    {
        string localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        if (!Directory.Exists(localesDir))
            return;
        foreach (string file in Directory.GetFiles(localesDir, "*.json"))
        {
            try
            {
                string code = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
                if (parsed is not null)
                    _tables[code] = new Dictionary<string, string>(parsed, StringComparer.Ordinal);
            }
            catch
            {
                // Ignore malformed external locale file
            }
        }
    }
}
