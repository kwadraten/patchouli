using System.Globalization;
using Avalonia.Data.Converters;

namespace Patchouli.UI.Converters;

public sealed class ItemTypeDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return BibliographyText.ItemType(value as string);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
