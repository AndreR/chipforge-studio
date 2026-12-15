using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace ChipForge.Gui.Shell;

public enum StudioDialogResult
{
    Cancel,
    Secondary,
    Primary,
}

public enum StudioDialogTone
{
    Warning,
    Info,
}

/// <summary>
/// Unified Studio-Chrome confirmation and warning dialog used across the application.
/// </summary>
public partial class StudioConfirmDialog : Window
{
    public StudioDialogResult Result { get; private set; } = StudioDialogResult.Cancel;

    public StudioConfirmDialog()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Result = StudioDialogResult.Cancel;
                e.Handled = true;
                Close();
            }
        };
    }

    public StudioConfirmDialog(
        string title,
        string primaryText,
        string cancelText,
        string? secondaryText = null,
        StudioDialogTone tone = StudioDialogTone.Warning,
        string? iconResourceKey = null,
        double width = 472,
        bool isPrimaryDefault = false) : this()
    {
        Title = title;
        Width = width;

        CancelBtn.Content = cancelText;
        PrimaryBtn.Content = primaryText;
        PrimaryBtn.IsDefault = isPrimaryDefault;

        if (!string.IsNullOrWhiteSpace(secondaryText))
        {
            SecondaryBtn.Content = secondaryText;
            SecondaryBtn.IsVisible = true;
        }

        string bgKey = tone == StudioDialogTone.Info ? "VfdCyanSoftBrush" : "AccentSoftBrush";
        string fgKey = tone == StudioDialogTone.Info ? "VfdCyanTextBrush" : "AccentBrush";
        IconBadge.Bind(Border.BackgroundProperty, this.GetResourceObservable(bgKey));
        DialogIcon.Bind(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, this.GetResourceObservable(fgKey));

        string iconKey = iconResourceKey ?? "IconWarning";
        if (Application.Current?.TryFindResource(iconKey, ActualThemeVariant, out var iconObj) == true
            && iconObj is Geometry geometry)
        {
            DialogIcon.Data = geometry;
        }
    }

    /// <summary>Sets a plain localized message string.</summary>
    public StudioConfirmDialog WithMessage(string message)
    {
        MessageText.Inlines?.Clear();
        MessageText.Text = message;
        return this;
    }

    /// <summary>
    /// Formats a localized template containing <c>{0}</c> with the subject highlighted in phosphor cyan.
    /// </summary>
    public StudioConfirmDialog WithHighlightedMessage(string formatTemplate, string? highlight)
    {
        int idx = string.IsNullOrWhiteSpace(highlight)
            ? -1
            : formatTemplate.IndexOf("{0}", StringComparison.Ordinal);

        if (idx < 0 || string.IsNullOrWhiteSpace(highlight))
            return WithMessage(formatTemplate);

        MessageText.Text = null;
        var inlines = MessageText.Inlines ??= [];
        inlines.Clear();

        string prefix = formatTemplate[..idx];
        string suffix = formatTemplate[(idx + 3)..];
        if (prefix.Length > 0)
            inlines.Add(new Run(prefix));

        var highlightRun = new Run(highlight)
        {
            FontWeight = FontWeight.SemiBold,
        };
        highlightRun.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("VfdCyanTextBrush"));
        inlines.Add(highlightRun);

        if (suffix.Length > 0)
            inlines.Add(new Run(suffix));

        return this;
    }

    public async Task<StudioDialogResult> ShowDialogAsync(Window owner)
    {
        await ShowDialog(owner);
        return Result;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Result = StudioDialogResult.Cancel;
        Close();
    }

    private void OnSecondaryClick(object? sender, RoutedEventArgs e)
    {
        Result = StudioDialogResult.Secondary;
        Close();
    }

    private void OnPrimaryClick(object? sender, RoutedEventArgs e)
    {
        Result = StudioDialogResult.Primary;
        Close();
    }
}
