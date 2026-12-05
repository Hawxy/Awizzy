using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Awizzy.App.Converters;

/// <summary>Colors an Aurora branch status chip: green when available, blue while in progress,
/// red for failures, gray otherwise.</summary>
public class BranchStatusToChipBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush Other = new(Color.Parse("#64748B"));
    private static readonly SolidColorBrush Busy = new(Color.Parse("#2563EB"));
    private static readonly SolidColorBrush Available = new(Color.Parse("#16A34A"));
    private static readonly SolidColorBrush Failed = new(Color.Parse("#DC2626"));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value as string)?.ToLowerInvariant() switch
        {
            "available" => Available,
            "failed" or "incompatible-network" or "insufficient-capacity" => Failed,
            { } s when s.EndsWith("ing", StringComparison.Ordinal) => Busy,
            _ => Other,
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
