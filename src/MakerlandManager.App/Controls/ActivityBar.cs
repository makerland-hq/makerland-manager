using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace MakerlandManager.App.Controls;

/// <summary>One segment that slides across from left to right while something is being read.</summary>
public sealed class ActivityBar : Control
{
    private const double Segment = 0.3;

    /// <summary>How far across the segment is: just off the left edge at 0, just off the right at 1.</summary>
    public static readonly StyledProperty<double> PhaseProperty =
        AvaloniaProperty.Register<ActivityBar, double>(nameof(Phase));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<ActivityBar, IBrush?>(nameof(Fill));

    static ActivityBar() => AffectsRender<ActivityBar>(PhaseProperty, FillProperty);

    public double Phase
    {
        get => GetValue(PhaseProperty);
        set => SetValue(PhaseProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width * Segment;
        context.FillRectangle(Fill ?? Brushes.Transparent, new Rect((Phase * (Bounds.Width + width)) - width, 0, width, Bounds.Height));
    }
}
