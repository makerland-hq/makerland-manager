using Avalonia.Data.Converters;

namespace MakerlandManager.App.ViewModels;

public static class Converters
{
    public static readonly IValueConverter NotesHeight =
        new FuncValueConverter<bool, double>(full => full ? double.PositiveInfinity : 240);

    public static readonly IValueConverter ElapsedLabel =
        new FuncValueConverter<bool, string>(live => live ? "Elapsed" : "Total");
}
