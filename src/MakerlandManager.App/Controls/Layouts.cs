using Avalonia;
using Avalonia.Controls;

namespace MakerlandManager.App.Controls;

/// <summary>The widest content seen in each column of a table, which its header and rows share.</summary>
public sealed class ColumnWidths(int count)
{
    private readonly double[] widths = new double[count];

    public event EventHandler? Changed;

    public int Count => count;

    public double Total => widths.Sum();

    public double this[int column] => widths[column];

    public void Fit(ReadOnlySpan<double> content)
    {
        var grew = false;
        for (var i = 0; i < count; i++)
        {
            if (content[i] > widths[i])
            {
                widths[i] = content[i];
                grew = true;
            }
        }

        if (grew)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}

/// <summary>
/// The VM table's header or one of its rows. Each column is as wide as its widest content, and the space left over is
/// shared equally as the gaps between them.
/// </summary>
public sealed class VmColumns : Panel
{
    private const double MinGap = 12;

    /// <summary>Set on the element around the header and the rows.</summary>
    public static readonly AttachedProperty<ColumnWidths?> WidthsProperty =
        AvaloniaProperty.RegisterAttached<VmColumns, Control, ColumnWidths?>("Widths", inherits: true);

    public static ColumnWidths? GetWidths(Control control) => control.GetValue(WidthsProperty);

    public static void SetWidths(Control control, ColumnWidths? value) => control.SetValue(WidthsProperty, value);

    private ColumnWidths? following;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow(GetWidths(this));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Follow(null);
    }

    private void Follow(ColumnWidths? widths)
    {
        following?.Changed -= OnWidthsChanged;
        following = widths;
        following?.Changed += OnWidthsChanged;
        InvalidateMeasure();
    }

    private void OnWidthsChanged(object? sender, EventArgs e) => InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        if (following is not { } widths)
        {
            return default;
        }

        Span<double> content = stackalloc double[widths.Count];
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            var column = Grid.GetColumn(child);
            content[column] = Math.Max(content[column], Math.Ceiling(child.DesiredSize.Width));
        }

        widths.Fit(content);
        var (scale, _) = Layout(widths, availableSize.Width);
        var height = 0.0;
        foreach (var child in Children)
        {
            child.Measure(new Size(widths[Grid.GetColumn(child)] * scale, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : widths.Total + (MinGap * widths.Count), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (following is not { } widths)
        {
            return finalSize;
        }

        var (scale, gap) = Layout(widths, finalSize.Width);
        Span<double> lefts = stackalloc double[widths.Count];
        for (var i = 1; i < widths.Count; i++)
        {
            lefts[i] = lefts[i - 1] + (widths[i - 1] * scale) + gap;
        }

        foreach (var child in Children)
        {
            var column = Grid.GetColumn(child);
            child.Arrange(new Rect(lefts[column], 0, widths[column] * scale, finalSize.Height));
        }

        return finalSize;
    }

    /// <summary>How much to shrink the columns when they don't fit, and the gap after each.</summary>
    private static (double Scale, double Gap) Layout(ColumnWidths widths, double available)
    {
        if (!double.IsFinite(available) || widths.Total <= 0)
        {
            return (1, MinGap);
        }

        var room = Math.Max(0, available - (MinGap * widths.Count));
        return widths.Total > room ? (room / widths.Total, MinGap) : (1, (available - widths.Total) / widths.Count);
    }
}

/// <summary>Label and value pairs, two columns, like the mock-up's definition lists.</summary>
public sealed class DefinitionList : Grid
{
    public DefinitionList()
    {
        ColumnDefinitions = new ColumnDefinitions("110,*");
        RowSpacing = 8;
        ColumnSpacing = 12;
    }
}
