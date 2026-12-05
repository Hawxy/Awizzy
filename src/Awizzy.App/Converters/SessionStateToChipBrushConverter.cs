using System.Globalization;
using Avalonia.Data.Converters;
using Awizzy.Core.Models;

namespace Awizzy.App.Converters;

public class SessionStateToChipBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            SessionState.Active => ChipBrushes.Good,
            SessionState.Starting or SessionState.Refreshing => ChipBrushes.Busy,
            SessionState.Error => ChipBrushes.Bad,
            _ => ChipBrushes.Neutral,
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
