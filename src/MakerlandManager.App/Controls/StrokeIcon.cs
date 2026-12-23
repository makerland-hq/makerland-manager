using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MakerlandManager.App.Controls;

/// <summary>A stroked icon drawn on a 24-unit grid in the text colour, like the design system's inline SVGs.</summary>
public sealed class StrokeIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<StrokeIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<StrokeIcon, double>(nameof(StrokeThickness), 2);

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<StrokeIcon>();

    static StrokeIcon() => AffectsRender<StrokeIcon>(DataProperty, StrokeThicknessProperty, ForegroundProperty);

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public double StrokeThickness
    {
        get => GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Data is null || Foreground is null)
        {
            return;
        }

        var scale = Math.Min(Bounds.Width, Bounds.Height) / 24;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            context.DrawGeometry(null, new Pen(Foreground, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), Data);
        }
    }
}

public sealed class StatusDot : Control
{
    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<StatusDot, IBrush?>(nameof(Fill));

    /// <summary>A ring instead of a disc, for a VM that is off.</summary>
    public static readonly StyledProperty<bool> HollowProperty =
        AvaloniaProperty.Register<StatusDot, bool>(nameof(Hollow));

    static StatusDot() => AffectsRender<StatusDot>(FillProperty, HollowProperty);

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public bool Hollow
    {
        get => GetValue(HollowProperty);
        set => SetValue(HollowProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var r = Math.Min(Bounds.Width, Bounds.Height) / 2;
        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (Hollow)
        {
            context.DrawEllipse(null, new Pen(Fill, 1.5), center, r - 0.75, r - 0.75);
        }
        else
        {
            context.DrawEllipse(Fill, null, center, r, r);
        }
    }
}
