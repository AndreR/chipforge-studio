using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Modern searchable offline in-app manual for ChipForge Studio (triggered via F1 or Header '?').</summary>
public partial class HelpWindow : Window
{
    [GeneratedRegex(@"(?<!\w)'([^'\r\n]{1,36})'(?!\w)|(\b(?:(?:Ctrl|Strg|Shift|Umschalt|Umsch\.|Alt|Cmd)\+)+(?:[A-Z0-9~]+|F\d{1,2}|Space|Leertaste|Pfeilen?|Arrows?|Klick|Click|Drag|Ziehen)\b|\bF(?:[1-9]|1[0-2])\b)")]
    private static partial Regex InlineBadgeRegex();

    private static readonly FontFamily DiagramMonoFont = FontFamily.Parse("JetBrains Mono, Consolas, monospace");

    private readonly IReadOnlyList<HelpArticle> _allArticles;
    private List<HelpArticle> _filteredArticles;
    private string _selectedId = "";

    public HelpWindow() : this(Workspace.Project) { }

    public HelpWindow(Workspace activeWorkspace)
    {
        InitializeComponent();
        Title = Loc.Instance["HelpWindowTitle"];
        _allArticles = HelpCatalog.GetArticles(Loc.Instance.CurrentLanguage);
        _filteredArticles = _allArticles.ToList();

        int defIdx = HelpCatalog.FindDefaultIndexForWorkspace(_allArticles, activeWorkspace);
        _selectedId = _allArticles[defIdx].Id;

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };

        RebuildNavigation();
        RenderSelectedArticle();
        ActualThemeVariantChanged += OnActualThemeVariantChanged;
        Closed += OnWindowClosed;
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e)
    {
        RebuildNavigation();
        RenderSelectedArticle();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        Closed -= OnWindowClosed;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is TextBox) return;
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        string q = (SearchBox.Text ?? "").Trim();
        if (q.Length == 0)
        {
            _filteredArticles = _allArticles.ToList();
        }
        else
        {
            _filteredArticles = _allArticles
                .Where(a => MatchesArticle(a, q))
                .ToList();
        }

        if (_filteredArticles.Count > 0 && !_filteredArticles.Any(a => a.Id == _selectedId))
            _selectedId = _filteredArticles[0].Id;

        RebuildNavigation();
        RenderSelectedArticle();
    }

    private static bool MatchesArticle(HelpArticle a, string q)
    {
        if (a.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            a.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var s in a.Sections)
        {
            if (s.Heading.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Body.Contains(q, StringComparison.OrdinalIgnoreCase))
                return true;
            if (s.Rows is not null && s.Rows.Any(r =>
                    r.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Description.Contains(q, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private IBrush ThemeBrush(string key, string fallbackHex) =>
        this.TryFindResource(key, ActualThemeVariant, out var obj) && obj is IBrush b
            ? b
            : SolidColorBrush.Parse(fallbackHex);

    private void RebuildNavigation()
    {
        NavList.Children.Clear();
        var accent = ThemeBrush("AccentBrush", "#FF9F2E");
        var textPrim = ThemeBrush("TextPrimaryBrush", "#DCE5F3");
        var textMuted = ThemeBrush("TextMutedBrush", "#7F93B3");

        foreach (var article in _filteredArticles)
        {
            var a = article;
            bool active = a.Id == _selectedId;
            var btn = new Button
            {
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = a.Title,
                            FontSize = 12,
                            FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                            Foreground = active ? accent : textPrim,
                        },
                        new TextBlock
                        {
                            Text = a.SidebarSubtitle,
                            FontSize = 9.5,
                            Foreground = textMuted,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        },
                    },
                },
            };
            btn.Classes.Add("helpNav");
            if (active) btn.Classes.Add("active");
            btn.Click += (_, _) =>
            {
                _selectedId = a.Id;
                RebuildNavigation();
                RenderSelectedArticle();
                ArticleScroll.Offset = Vector.Zero;
            };
            NavList.Children.Add(btn);
        }
    }

    private void RenderSelectedArticle()
    {
        ArticleHost.Children.Clear();
        var textPrim = ThemeBrush("TextPrimaryBrush", "#F0F5FC");
        var textSec = ThemeBrush("TextSecondaryBrush", "#C4D4EB");
        var accent = ThemeBrush("AccentBrush", "#F0B45A");
        var line = ThemeBrush("LineSubtleBrush", "#1F293B");
        var bgCard = ThemeBrush("BgCardBrush", "#0F141F");

        var article = _filteredArticles.FirstOrDefault(a => a.Id == _selectedId);
        if (article is null)
        {
            ArticleHost.Children.Add(new TextBlock
            {
                Text = Loc.Instance["HelpNoResults"],
                FontSize = 13,
                Foreground = textSec,
                Margin = new Thickness(0, 20, 0, 0),
            });
            return;
        }

        // Title header
        ArticleHost.Children.Add(new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock
                {
                    Text = article.Title,
                    FontSize = 21,
                    FontWeight = FontWeight.Bold,
                    Foreground = textPrim,
                },
                new TextBlock
                {
                    Text = article.Subtitle,
                    FontSize = 12,
                    Foreground = textSec,
                },
            },
        });

        ArticleHost.Children.Add(new Border { Height = 1, Background = line });

        if (string.Equals(article.Id, "quickstart", StringComparison.Ordinal))
            ArticleHost.Children.Add(BuildQuickStartFlowDiagram());
        else if (string.Equals(article.Id, "tracker", StringComparison.Ordinal))
            ArticleHost.Children.Add(BuildTrackerCellAnatomyDiagram());

        foreach (var sec in article.Sections)
        {
            var card = new StackPanel { Spacing = 8 };
            card.Children.Add(new TextBlock
            {
                Text = sec.Heading,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                Foreground = accent,
            });
            card.Children.Add(BuildFormattedBodyTextBlock(sec.Body, textPrim, "TextPrimaryBrush"));

            if (sec.Rows is { Count: > 0 } rows)
            {
                var tbl = new StackPanel { Spacing = 4 };
                foreach (var row in rows)
                {
                    var grid = new Grid
                    {
                        ColumnDefinitions = ColumnDefinitions.Parse("135,*"),
                        ColumnSpacing = 12,
                    };
                    var keyChip = CreateKeycapBadge(
                        row.Key,
                        "VfdCyanSoftBrush",
                        "VfdCyanLineBrush",
                        "VfdCyanTextBrush",
                        isMono: true,
                        fontSize: 10.5,
                        padding: new Thickness(6, 2));
                    var desc = BuildFormattedBodyTextBlock(row.Description, textSec, "TextSecondaryBrush", fontSize: 11.5, lineHeight: 21);
                    desc.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(keyChip, 0);
                    Grid.SetColumn(desc, 1);
                    grid.Children.Add(keyChip);
                    grid.Children.Add(desc);
                    tbl.Children.Add(grid);
                }
                card.Children.Add(new Border
                {
                    Background = bgCard,
                    BorderBrush = line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 9),
                    Child = tbl,
                });
            }

            ArticleHost.Children.Add(card);
        }
    }

    private static TextBlock BuildFormattedBodyTextBlock(
        string text,
        IBrush textBrush,
        string quotedActionFgBrushKey,
        double fontSize = 12,
        double lineHeight = 22)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            LineHeight = lineHeight,
            Foreground = textBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        var inlines = tb.Inlines ??= [];
        int lastIdx = 0;
        foreach (Match m in InlineBadgeRegex().Matches(text))
        {
            if (m.Index > lastIdx)
                inlines.Add(new Run(text[lastIdx..m.Index]));

            bool isQuotedAction = m.Groups[1].Success;
            string label = isQuotedAction ? m.Groups[1].Value : m.Groups[2].Value;
            var badge = CreateKeycapBadge(
                label,
                isQuotedAction ? "BgControlBrush" : "VfdCyanSoftBrush",
                isQuotedAction ? "LineStrongBrush" : "VfdCyanLineBrush",
                isQuotedAction ? quotedActionFgBrushKey : "VfdCyanTextBrush",
                isMono: !isQuotedAction,
                fontSize: 10.5,
                padding: new Thickness(5, 0),
                margin: new Thickness(2, 2, 2, -2));
            inlines.Add(new InlineUIContainer(badge) { BaselineAlignment = BaselineAlignment.Center });
            lastIdx = m.Index + m.Length;
        }
        if (lastIdx < text.Length)
            inlines.Add(new Run(text[lastIdx..]));
        return tb;
    }

    private static Border CreateKeycapBadge(
        string label,
        string bgBrushKey,
        string borderBrushKey,
        string fgBrushKey,
        bool isMono,
        double fontSize,
        Thickness padding,
        Thickness? margin = null)
    {
        var innerText = new TextBlock
        {
            Text = label,
            FontSize = fontSize,
            LineHeight = fontSize + 3.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (isMono)
            innerText.FontFamily = DiagramMonoFont;
        innerText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(fgBrushKey);

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = padding,
            Margin = margin ?? default,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = innerText,
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension(bgBrushKey);
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension(borderBrushKey);
        return border;
    }

    private static Control BuildQuickStartFlowDiagram()
    {
        var strip = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 8,
            LineSpacing = 6,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        strip.Children.Add(CreateFlowStepPill(
            Loc.Instance["HelpFlowInput"],
            "BgInputBrush",
            "LineSubtleBrush",
            "TextPrimaryBrush",
            isMono: true));
        strip.Children.Add(CreateFlowArrow());
        strip.Children.Add(CreateFlowStepPill(
            Loc.Instance["HelpFlowConvert"],
            "AccentSoftBrush",
            "AccentLineBrush",
            "AccentBrush",
            isMono: false));
        strip.Children.Add(CreateFlowArrow());
        strip.Children.Add(CreateFlowStepPill(
            Loc.Instance["HelpFlowOutput"],
            "VfdCyanSoftBrush",
            "VfdCyanLineBrush",
            "VfdCyanTextBrush",
            isMono: true));

        return strip;
    }

    private static Border CreateFlowStepPill(
        string text,
        string bgBrushKey,
        string borderBrushKey,
        string fgBrushKey,
        bool isMono)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (isMono)
            label.FontFamily = DiagramMonoFont;
        label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(fgBrushKey);

        var pill = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label,
        };
        pill[!Border.BackgroundProperty] = new DynamicResourceExtension(bgBrushKey);
        pill[!Border.BorderBrushProperty] = new DynamicResourceExtension(borderBrushKey);
        return pill;
    }

    private static TextBlock CreateFlowArrow()
    {
        var arrow = new TextBlock
        {
            Text = "→",
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
        };
        arrow[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");
        return arrow;
    }

    private static Control BuildTrackerCellAnatomyDiagram()
    {
        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            RowDefinitions = RowDefinitions.Parse("Auto,Auto"),
            RowSpacing = 4,
        };
        Grid.SetIsSharedSizeScope(root, true);

        var cellGrid = new Grid
        {
            ColumnSpacing = 16,
        };
        cellGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TrackerColNote" });
        cellGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TrackerColInst" });
        cellGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TrackerColFx" });

        // Match TrackerGridControl cell palette: primary Note, V1 cyan Inst, blue FX
        cellGrid.Children.Add(CreateTrackerToken("C-4", "TextPrimaryBrush", 0));
        cellGrid.Children.Add(CreateTrackerToken("04", "VfdCyanBrush", 1));
        cellGrid.Children.Add(CreateTrackerToken("689", "SoloBrush", 2));

        var cellBox = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = cellGrid,
        };
        cellBox[!Border.BackgroundProperty] = new DynamicResourceExtension("BgInputBrush");
        cellBox[!Border.BorderBrushProperty] = new DynamicResourceExtension("LineSubtleBrush");
        Grid.SetRow(cellBox, 0);
        root.Children.Add(cellBox);

        var labelGrid = new Grid
        {
            ColumnSpacing = 16,
            Margin = new Thickness(13, 0, 13, 0),
        };
        labelGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TrackerColNote" });
        labelGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TrackerColInst" });
        labelGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "TrackerColFx" });

        labelGrid.Children.Add(CreateTrackerColumnLabel(Loc.Instance["HelpTrackerColNote"], 0));
        labelGrid.Children.Add(CreateTrackerColumnLabel(Loc.Instance["HelpTrackerColInst"], 1));
        labelGrid.Children.Add(CreateTrackerColumnLabel(Loc.Instance["HelpTrackerColFx"], 2));

        Grid.SetRow(labelGrid, 1);
        root.Children.Add(labelGrid);

        return root;
    }

    private static TextBlock CreateTrackerToken(string token, string fgBrushKey, int col)
    {
        var tb = new TextBlock
        {
            Text = token,
            FontFamily = DiagramMonoFont,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(fgBrushKey);
        Grid.SetColumn(tb, col);
        return tb;
    }

    private static TextBlock CreateTrackerColumnLabel(string text, int col)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextMutedBrush");
        Grid.SetColumn(tb, col);
        return tb;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
