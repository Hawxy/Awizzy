namespace Awizzy.App.ViewModels;

internal static class RelativeTime
{
    /// <summary>A positive duration as "2d 3h", "5h 07m", or "12m".</summary>
    public static string Format(TimeSpan duration) =>
        duration.TotalDays >= 1 ? $"{(int)duration.TotalDays}d {duration.Hours}h"
        : duration.TotalHours >= 1 ? $"{(int)duration.TotalHours}h {duration.Minutes:D2}m"
        : $"{duration.Minutes}m";
}
