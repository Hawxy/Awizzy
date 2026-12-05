using System.Globalization;
using Avalonia.Data.Converters;
using Awizzy.Core.Models;

namespace Awizzy.App.Converters;

/// <summary>Colors an Aurora branch's status chip.</summary>
public class BranchStatusToChipBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            AuroraBranch { IsAvailable: true } => ChipBrushes.Good,
            AuroraBranch { IsFailed: true } => ChipBrushes.Bad,
            AuroraBranch { IsTransitional: true } => ChipBrushes.Busy,
            _ => ChipBrushes.Neutral,
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
