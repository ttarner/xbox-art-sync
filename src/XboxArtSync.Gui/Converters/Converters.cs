using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace XboxArtSync.Gui.Converters;

public sealed class BooleanToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var boolValue = value is true;
        if (Invert) boolValue = !boolValue;
        return boolValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Visible ^ Invert;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isNull = value is null || (value is string s && string.IsNullOrWhiteSpace(s));
        if (Invert) isNull = !isNull;
        return isNull ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ResolutionToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush HighResBrush = new(Color.FromRgb(16, 185, 129)); // #10B981 (Emerald)
    private static readonly SolidColorBrush LowResBrush = new(Color.FromRgb(245, 158, 11));  // #F59E0B (Amber)
    private static readonly SolidColorBrush DefaultBrush = new(Color.FromRgb(148, 163, 184)); // #94A3B8 (Slate)

    static ResolutionToBrushConverter()
    {
        HighResBrush.Freeze();
        LowResBrush.Freeze();
        DefaultBrush.Freeze();
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string res && res.Contains('×'))
        {
            var parts = res.Split('×');
            if (parts.Length == 2 && int.TryParse(parts[0].Trim(), out var w) && int.TryParse(parts[1].Trim(), out var h))
            {
                return (w >= 600 && h >= 600) ? HighResBrush : LowResBrush;
            }
        }
        return DefaultBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush PlannedBrush = new(Color.FromRgb(245, 158, 11));  // #F59E0B (Amber)
    private static readonly SolidColorBrush ManagedBrush = new(Color.FromRgb(16, 185, 129));  // #10B981 (Emerald)
    private static readonly SolidColorBrush SkippedBrush = new(Color.FromRgb(100, 116, 139)); // #64748B (Slate)
    private static readonly SolidColorBrush DiscoveredBrush = new(Color.FromRgb(59, 130, 246)); // #3B82F6 (Blue)
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromRgb(239, 68, 68));    // #EF4444 (Rose)

    static StatusToBrushConverter()
    {
        PlannedBrush.Freeze();
        ManagedBrush.Freeze();
        SkippedBrush.Freeze();
        DiscoveredBrush.Freeze();
        ErrorBrush.Freeze();
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string status)
        {
            if (status.StartsWith("Planned", StringComparison.OrdinalIgnoreCase)) return PlannedBrush;
            if (status.StartsWith("Managed", StringComparison.OrdinalIgnoreCase) ||
                status.StartsWith("success", StringComparison.OrdinalIgnoreCase) ||
                status.StartsWith("restored", StringComparison.OrdinalIgnoreCase)) return ManagedBrush;
            if (status.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) ||
                status.StartsWith("No replacement", StringComparison.OrdinalIgnoreCase)) return SkippedBrush;
            if (status.StartsWith("Error", StringComparison.OrdinalIgnoreCase) ||
                status.StartsWith("failed", StringComparison.OrdinalIgnoreCase)) return ErrorBrush;
        }
        return DiscoveredBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LibraryToColorConverter : IValueConverter
{
    private static readonly SolidColorBrush SteamBrush = new(Color.FromRgb(102, 192, 244)); // #66C0F4
    private static readonly SolidColorBrush EpicBrush = new(Color.FromRgb(245, 245, 245));  // #F5F5F5
    private static readonly SolidColorBrush DefaultBrush = new(Color.FromRgb(160, 174, 192));

    static LibraryToColorConverter()
    {
        SteamBrush.Freeze();
        EpicBrush.Freeze();
        DefaultBrush.Freeze();
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var lib = value?.ToString()?.ToLowerInvariant();
        return lib switch
        {
            "steam" => SteamBrush,
            "epic" or "epic games" => EpicBrush,
            _ => DefaultBrush
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
