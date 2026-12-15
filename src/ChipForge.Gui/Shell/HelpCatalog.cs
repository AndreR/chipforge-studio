using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

public sealed record HelpRow(string Key, string Description);

public sealed record HelpSection(string Heading, string Body, IReadOnlyList<HelpRow>? Rows = null);

public sealed record HelpArticle(
    string Id,
    string Title,
    string Subtitle,
    string SidebarSubtitle,
    Workspace? RelatedWorkspace,
    IReadOnlyList<HelpSection> Sections);

/// <summary>Localized offline manual &amp; reference catalog loaded from <c>Locales/Help/&lt;lang&gt;.json</c>.</summary>
public static class HelpCatalog
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<HelpArticle>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static IReadOnlyList<HelpArticle> GetArticles(string language)
    {
        string norm = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim().ToLowerInvariant();
        return Cache.GetOrAdd(norm, LoadForLanguage);
    }

    public static int FindDefaultIndexForWorkspace(IReadOnlyList<HelpArticle> articles, Workspace ws)
    {
        for (int i = 0; i < articles.Count; i++)
            if (articles[i].RelatedWorkspace == ws)
                return i;
        return 0;
    }

    private static IReadOnlyList<HelpArticle> LoadForLanguage(string lang)
    {
        string helpDir = Path.Combine(AppContext.BaseDirectory, "Locales", "Help");
        string langPath = Path.Combine(helpDir, $"{lang}.json");
        if (File.Exists(langPath) && TryParseJson(File.ReadAllText(langPath)) is { Count: > 0 } loaded)
            return loaded;

        string enPath = Path.Combine(helpDir, "en.json");
        if (!string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase)
            && File.Exists(enPath)
            && TryParseJson(File.ReadAllText(enPath)) is { Count: > 0 } enLoaded)
            return enLoaded;

        return LoadEmbeddedEnglish();
    }

    private static IReadOnlyList<HelpArticle> LoadEmbeddedEnglish()
    {
        var asm = Assembly.GetExecutingAssembly();
        foreach (string name in asm.GetManifestResourceNames())
        {
            if (name.EndsWith("Locales.Help.en.json", StringComparison.OrdinalIgnoreCase))
            {
                using var s = asm.GetManifestResourceStream(name);
                if (s is not null)
                {
                    using var sr = new StreamReader(s);
                    if (TryParseJson(sr.ReadToEnd()) is { Count: > 0 } parsed)
                        return parsed;
                }
            }
        }
        return [];
    }

    private static IReadOnlyList<HelpArticle>? TryParseJson(string json)
    {
        try
        {
            var doc = JsonSerializer.Deserialize<HelpCatalogDto>(json, JsonOptions);
            if (doc?.Articles is null || doc.Articles.Count == 0)
                return null;

            var list = new List<HelpArticle>(doc.Articles.Count);
            foreach (var a in doc.Articles)
            {
                Workspace? ws = !string.IsNullOrWhiteSpace(a.Workspace)
                    && Enum.TryParse<Workspace>(a.Workspace, ignoreCase: true, out var parsedWs)
                    ? parsedWs
                    : null;

                var sections = new List<HelpSection>(a.Sections?.Count ?? 0);
                if (a.Sections is not null)
                {
                    foreach (var s in a.Sections)
                    {
                        IReadOnlyList<HelpRow>? rows = null;
                        if (s.Rows is { Count: > 0 })
                        {
                            var rList = new List<HelpRow>(s.Rows.Count);
                            foreach (var r in s.Rows)
                                rList.Add(new HelpRow(r.Key ?? "", r.Description ?? ""));
                            rows = rList;
                        }
                        sections.Add(new HelpSection(s.Heading ?? "", s.Body ?? "", rows));
                    }
                }
                string fullSubtitle = a.Subtitle ?? "";
                list.Add(new HelpArticle(a.Id ?? "", a.Title ?? "", fullSubtitle, ShortenSidebarSubtitle(fullSubtitle), ws, sections));
            }
            return list;
        }
        catch
        {
            return null;
        }
    }

    private static readonly string[] SubtitleSeparators =
    [
        ", ", " & ", " · ", " und ", " and ", " oder ", " or ", " et ", " y ", " e ", " ja ", " és ", " en ", " i ", " och "
    ];

    internal static string ShortenSidebarSubtitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        string trimmed = raw.Trim();
        var rawParts = trimmed.Split(SubtitleSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (rawParts.Length >= 2)
        {
            var terms = new List<string>(3);
            int totalLen = 0;
            foreach (var part in rawParts)
            {
                string clean = part.Trim().TrimEnd('-', '–', ',');
                if (clean.Length == 0)
                    continue;
                if (terms.Count == 3)
                    break;
                int addedLen = terms.Count == 0 ? clean.Length : 3 + clean.Length; // " · "
                if (terms.Count > 0 && totalLen + addedLen > 38)
                    break;
                if (terms.Count == 0 && clean.Length > 38)
                    return TrimAtWordBoundary(clean, 38);
                terms.Add(clean);
                totalLen += addedLen;
            }
            if (terms.Count > 0)
                return string.Join(" · ", terms);
        }

        return trimmed.Length <= 38 ? trimmed : TrimAtWordBoundary(trimmed, 38);
    }

    private static string TrimAtWordBoundary(string text, int maxLen)
    {
        if (text.Length <= maxLen)
            return text;
        int cut = text.LastIndexOf(' ', maxLen);
        if (cut >= 12)
            return text[..cut].TrimEnd(',', '-', '–', ' ');
        return text[..maxLen].TrimEnd(',', '-', '–', ' ');
    }

    private sealed class HelpCatalogDto
    {
        [JsonPropertyName("articles")] public List<HelpArticleDto>? Articles { get; set; }
    }

    private sealed class HelpArticleDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("subtitle")] public string? Subtitle { get; set; }
        [JsonPropertyName("workspace")] public string? Workspace { get; set; }
        [JsonPropertyName("sections")] public List<HelpSectionDto>? Sections { get; set; }
    }

    private sealed class HelpSectionDto
    {
        [JsonPropertyName("heading")] public string? Heading { get; set; }
        [JsonPropertyName("body")] public string? Body { get; set; }
        [JsonPropertyName("rows")] public List<HelpRowDto>? Rows { get; set; }
    }

    private sealed class HelpRowDto
    {
        [JsonPropertyName("key")] public string? Key { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
    }
}
