using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Modern searchable offline in-app manual for ChipForge Studio (triggered via F1 or Header '?').</summary>
public partial class HelpWindow : Window
{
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
                            Text = a.Subtitle,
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
        var okBrush = ThemeBrush("OkBrush", "#3DD6C6");
        var line = ThemeBrush("LineSubtleBrush", "#1F293B");
        var bgCard = ThemeBrush("BgCardBrush", "#0F141F");
        var bgCtrl = ThemeBrush("BgControlBrush", "#151C2B");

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
            card.Children.Add(new TextBlock
            {
                Text = sec.Body,
                FontSize = 12,
                LineHeight = 19,
                Foreground = textPrim,
                TextWrapping = TextWrapping.Wrap,
            });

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
                    var keyChip = new Border
                    {
                        Background = bgCtrl,
                        BorderBrush = line,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(7, 3),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = row.Key,
                            FontSize = 10.5,
                            FontFamily = FontFamily.Parse("Consolas, Cascadia Mono, monospace"),
                            FontWeight = FontWeight.SemiBold,
                            Foreground = okBrush,
                        },
                    };
                    var desc = new TextBlock
                    {
                        Text = row.Description,
                        FontSize = 11.5,
                        Foreground = textSec,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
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

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
