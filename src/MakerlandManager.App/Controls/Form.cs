using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace MakerlandManager.App.Controls;

/// <summary>A titled group of fields, like the mock-up's form sections.</summary>
public sealed class FormSection : HeaderedContentControl
{
    /// <summary>Shown at the right of the title, such as an Edit link or how old the data is.</summary>
    public static readonly StyledProperty<object?> AsideProperty =
        AvaloniaProperty.Register<FormSection, object?>(nameof(Aside));

    public object? Aside
    {
        get => GetValue(AsideProperty);
        set => SetValue(AsideProperty, value);
    }
}

/// <summary>A label in a 200-pixel column beside its control, with an optional hint under the control.</summary>
public sealed class FormField : HeaderedContentControl
{
    public static readonly StyledProperty<bool> RequiredProperty =
        AvaloniaProperty.Register<FormField, bool>(nameof(Required));

    public static readonly StyledProperty<string?> HintProperty =
        AvaloniaProperty.Register<FormField, string?>(nameof(Hint));

    public static readonly StyledProperty<string?> ErrorProperty =
        AvaloniaProperty.Register<FormField, string?>(nameof(Error));

    public bool Required
    {
        get => GetValue(RequiredProperty);
        set => SetValue(RequiredProperty, value);
    }

    public string? Hint
    {
        get => GetValue(HintProperty);
        set => SetValue(HintProperty, value);
    }

    public string? Error
    {
        get => GetValue(ErrorProperty);
        set => SetValue(ErrorProperty, value);
    }
}
