using Avalonia.Media;

namespace Awizzy.App.Converters;

/// <summary>Status chip fills shared by the session and branch tables.</summary>
internal static class ChipBrushes
{
    public static readonly SolidColorBrush Neutral = new(Color.Parse("#64748B"));
    public static readonly SolidColorBrush Busy = new(Color.Parse("#2563EB"));
    public static readonly SolidColorBrush Good = new(Color.Parse("#16A34A"));
    public static readonly SolidColorBrush Bad = new(Color.Parse("#DC2626"));
}
