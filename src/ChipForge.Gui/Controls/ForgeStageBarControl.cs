using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ChipForge.Gui.Controls;

/// <summary>
/// 4-segment color-coded pipeline progress bar for a Forge worker:
/// [0] Sweep (Cyan) · [1] Funnel (Violet) · [2] Polish (Amber) · [3] Multi-V / Stereo (Emerald).
/// Completed phases stay filled in their phase color while the active phase animates smoothly.
/// </summary>
public sealed class ForgeStageBarControl : Control
{
    public static readonly StyledProperty<int> StageIndexProperty =
        AvaloniaProperty.Register<ForgeStageBarControl, int>(nameof(StageIndex), -1);

    public static readonly StyledProperty<double> StageFillProperty =
        AvaloniaProperty.Register<ForgeStageBarControl, double>(nameof(StageFill), 0.0);

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<ForgeStageBarControl, bool>(nameof(IsActive), false);

    static ForgeStageBarControl()
    {
        AffectsRender<ForgeStageBarControl>(StageIndexProperty, StageFillProperty, IsActiveProperty);
    }

    public int StageIndex
    {
        get => GetValue(StageIndexProperty);
        set => SetValue(StageIndexProperty, value);
    }

    public double StageFill
    {
        get => GetValue(StageFillProperty);
        set => SetValue(StageFillProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    private static readonly IBrush[] DarkPhaseBrushes =
    [
        new SolidColorBrush(Color.Parse("#38BDF8")), // 0: Sweep (Cyan)
        new SolidColorBrush(Color.Parse("#A78BFA")), // 1: Funnel (Violet)
        new SolidColorBrush(Color.Parse("#F59E0B")), // 2: Polish (Amber)
        new SolidColorBrush(Color.Parse("#10B981")), // 3: Multi-V / Stereo (Emerald)
    ];

    private static readonly IBrush[] LightPhaseBrushes =
    [
        new SolidColorBrush(Color.Parse("#0284C7")), // 0: Sweep
        new SolidColorBrush(Color.Parse("#7C3AED")), // 1: Funnel
        new SolidColorBrush(Color.Parse("#D97706")), // 2: Polish
        new SolidColorBrush(Color.Parse("#059669")), // 3: Multi-V / Stereo
    ];

    private static readonly IBrush DarkTrackBrush = new SolidColorBrush(Color.Parse("#1E2533"));
    private static readonly IBrush LightTrackBrush = new SolidColorBrush(Color.Parse("#DCE2EC"));
    private static readonly IBrush TipHighlightBrush = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255));

    // Proportional weights for the 4 pipeline stages: Sweep (15%), Funnel (35%), Polish (28%), Multi-V (22%)
    private static readonly double[] SegmentWeights = [0.15, 0.35, 0.28, 0.22];

    public ForgeStageBarControl()
    {
        UpdateTooltip();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        UpdateTooltip();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
    }

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UpdateTooltip();

    private void UpdateTooltip() => ToolTip.SetTip(this, Loc.Instance["ForgeStageBarTip"]);

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 8 || h <= 2) return;

        bool isLight = ActualThemeVariant == ThemeVariant.Light;
        var track = isLight ? LightTrackBrush : DarkTrackBrush;
        var fills = isLight ? LightPhaseBrushes : DarkPhaseBrushes;

        const double gap = 3.0;
        double usableW = Math.Max(4.0, w - gap * (SegmentWeights.Length - 1));
        double radius = Math.Min(2.5, h * 0.5);

        int activeStage = IsActive ? StageIndex : -1;
        double activeFill = Math.Clamp(StageFill, 0.0, 1.0);

        double x = 0;
        for (int i = 0; i < SegmentWeights.Length; i++)
        {
            double segW = usableW * SegmentWeights[i];
            var segRect = new Rect(x, 0, segW, h);
            context.DrawRectangle(track, null, segRect, radius, radius);

            if (activeStage >= 0)
            {
                if (i < activeStage)
                {
                    context.DrawRectangle(fills[i], null, segRect, radius, radius);
                }
                else if (i == activeStage)
                {
                    double fillW = Math.Max(activeFill > 0.01 ? 3.0 : 0.0, segW * activeFill);
                    if (fillW > 0.5)
                    {
                        var fillRect = new Rect(x, 0, Math.Min(segW, fillW), h);
                        context.DrawRectangle(fills[i], null, fillRect, radius, radius);
                        if (fillW >= 4.0 && fillW < segW - 1.0)
                        {
                            var tipRect = new Rect(x + fillW - 2.0, 0.5, 2.0, Math.Max(1.0, h - 1.0));
                            context.DrawRectangle(TipHighlightBrush, null, tipRect, 1.0, 1.0);
                        }
                    }
                }
            }

            x += segW + gap;
        }
    }
}
