using System.Globalization;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace MakerlandManager.App.ViewModels;

public static class Converters
{
    public static readonly IValueConverter NotesHeight =
        new FuncValueConverter<bool, double>(full => full ? double.PositiveInfinity : 240);

    public static readonly IValueConverter ElapsedLabel =
        new FuncValueConverter<bool, string>(live => live ? "Elapsed" : "Total");

    public static readonly IValueConverter WholeNumber = new WholeNumberConverter();

    /// <summary>Text that isn't a whole number becomes 0, which validation refuses, and stays in the box as typed.</summary>
    private sealed class WholeNumberConverter : IValueConverter
    {
        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
        {
            0 => BindingOperations.DoNothing,
            int number => number.ToString(CultureInfo.InvariantCulture),
            _ => "",
        };

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            int.TryParse((value as string)?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
