using MakerlandManager.Core.Inventory;

namespace MakerlandManager.App.ViewModels;

public static class Format
{
    public static string Age(DateTimeOffset asOf, DateTimeOffset now)
    {
        var age = now - asOf;
        return age < TimeSpan.FromMinutes(1) ? "just now"
            : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
            : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago"
            : $"{(int)age.TotalDays} d ago";
    }

    public static string Duration(TimeSpan span) =>
        span < TimeSpan.FromHours(1) ? $"{Math.Max(1, (int)span.TotalMinutes)} min"
        : span < TimeSpan.FromDays(1) ? $"{(int)span.TotalHours} h"
        : $"{(int)span.TotalDays} d";

    public static string Memory(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GB" : $"{bytes >> 20} MB";

    public static string State(VmState state) => state switch
    {
        VmState.Running => "Running",
        VmState.Off => "Off",
        VmState.Saved => "Saved",
        VmState.Paused => "Paused",
        _ => "Other",
    };
}
