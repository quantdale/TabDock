using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;

namespace TabDock.Converters;

[ValueConversion(typeof(string), typeof(Brush))]
public sealed class ColorToBrushConverter : IValueConverter
{
    private const int MaxCacheEntries = 64;
    private static readonly ConcurrentDictionary<string, SolidColorBrush> s_frozenBrushCache = new(StringComparer.OrdinalIgnoreCase);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string key = value?.ToString() ?? "#2196F3";
        if (s_frozenBrushCache.TryGetValue(key, out SolidColorBrush? cached))
            return cached;

        try
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(key));
            if (brush.CanFreeze)
                brush.Freeze();
            if (s_frozenBrushCache.Count < MaxCacheEntries)
                s_frozenBrushCache.TryAdd(key, brush);
            return brush;
        }
        catch
        {
            return Brushes.Transparent;
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}
