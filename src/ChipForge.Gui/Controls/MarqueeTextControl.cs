using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace ChipForge.Gui.Controls;

/// <summary>
/// Single-line monospace-friendly text control that smoothly ping-pong scrolls horizontally
/// when the text exceeds the available width, and stays static when it fits.
/// </summary>
public sealed class MarqueeTextControl : Control
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarqueeTextControl, string?>(nameof(Text));

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<MarqueeTextControl, double>(nameof(FontSize), 10.0);

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<MarqueeTextControl, FontFamily>(
            nameof(FontFamily),
            new FontFamily("JetBrains Mono, Cascadia Mono, Consolas, monospace"));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<MarqueeTextControl, IBrush?>(nameof(Foreground), Brushes.White);

    private DispatcherTimer? _timer;
    private double _textWidth;
    private double _textHeight;
    private double _offsetX;
    private int _direction = 1; // +1 = scrolling left (offset increasing), -1 = scrolling back
    private int _pauseTicks = 28;

    static MarqueeTextControl()
    {
        AffectsRender<MarqueeTextControl>(TextProperty, FontSizeProperty, FontFamilyProperty, ForegroundProperty);
        AffectsMeasure<MarqueeTextControl>(TextProperty, FontSizeProperty, FontFamilyProperty);
    }

    public MarqueeTextControl()
    {
        ClipToBounds = true;
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            _offsetX = 0;
            _direction = 1;
            _pauseTicks = 28;
            UpdateTextTip();
            UpdateMetricsAndTimer();
        }
        else if (change.Property == FontSizeProperty || change.Property == FontFamilyProperty || change.Property == BoundsProperty)
        {
            UpdateMetricsAndTimer();
        }
    }

    private void UpdateTextTip()
    {
        ToolTip.SetTip(this, string.IsNullOrWhiteSpace(Text) || Text == Loc.Instance["ForgeWorkerIdle"] ? null : Text);
    }

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateTextTip();

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        StopTimer();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        UpdateTextTip();
        UpdateMetricsAndTimer();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        MeasureText();
        double w = double.IsInfinity(availableSize.Width) ? _textWidth : Math.Min(_textWidth, availableSize.Width);
        return new Size(w, Math.Max(14, _textHeight));
    }

    private FormattedText BuildFormattedText() => new(
        Text ?? "",
        CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight,
        new Typeface(FontFamily),
        FontSize,
        Foreground ?? Brushes.White);

    private void MeasureText()
    {
        var ft = BuildFormattedText();
        _textWidth = ft.WidthIncludingTrailingWhitespace;
        _textHeight = ft.Height;
    }

    private void UpdateMetricsAndTimer()
    {
        MeasureText();
        double overflow = _textWidth - Bounds.Width;
        if (overflow > 2.0 && Bounds.Width > 10.0)
        {
            if (_timer is null)
            {
                _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
                _timer.Tick += OnTick;
                _timer.Start();
            }
        }
        else
        {
            _offsetX = 0;
            StopTimer();
        }
        InvalidateVisual();
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _timer = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        double maxOffset = Math.Max(0, _textWidth - Bounds.Width + 4);
        if (maxOffset <= 1.0)
        {
            _offsetX = 0;
            StopTimer();
            InvalidateVisual();
            return;
        }

        if (_pauseTicks > 0)
        {
            _pauseTicks--;
            return;
        }

        _offsetX += _direction * 1.1;
        if (_offsetX >= maxOffset)
        {
            _offsetX = maxOffset;
            _direction = -1;
            _pauseTicks = 28;
        }
        else if (_offsetX <= 0)
        {
            _offsetX = 0;
            _direction = 1;
            _pauseTicks = 28;
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (string.IsNullOrEmpty(Text)) return;
        var ft = BuildFormattedText();
        double y = Math.Max(0, (Bounds.Height - ft.Height) * 0.5);
        context.DrawText(ft, new Point(-_offsetX, y));
    }
}
