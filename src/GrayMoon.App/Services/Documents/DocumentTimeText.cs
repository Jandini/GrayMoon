using System.Globalization;

namespace GrayMoon.App.Services.Documents;

/// <summary>The text of a last-modified time: short and relative in the grid, exact in the tooltip.</summary>
public static class DocumentTimeText
{
    public static string Exact(long utcTicks, TimeProvider clock)
    {
        if (!TryLocal(utcTicks, clock, out var local))
            return "Unknown";
        return local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    public static string Relative(long utcTicks, TimeProvider clock)
    {
        if (!TryLocal(utcTicks, clock, out var local))
            return "-";

        var now = clock.GetLocalNow();
        var age = now - local;
        if (age < TimeSpan.Zero)
            return local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        if (age < TimeSpan.FromMinutes(1))
            return "just now";
        if (age < TimeSpan.FromHours(1))
            return $"{(int)age.TotalMinutes} min ago";
        if (age < TimeSpan.FromHours(24))
            return $"{(int)age.TotalHours} h ago";

        var days = (now.Date - local.Date).Days;
        if (days <= 1)
            return $"yesterday {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        if (days < 14)
            return $"{days} days ago";
        return local.ToString(local.Year == now.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.InvariantCulture);
    }

    private static bool TryLocal(long utcTicks, TimeProvider clock, out DateTimeOffset local)
    {
        local = default;
        if (utcTicks < DateTime.MinValue.Ticks || utcTicks > DateTime.MaxValue.Ticks)
            return false;
        local = TimeZoneInfo.ConvertTime(new DateTimeOffset(utcTicks, TimeSpan.Zero), clock.LocalTimeZone);
        return true;
    }
}
