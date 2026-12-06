namespace JewelryManager.Api.Features.Books;

/// <summary>Today in Israel: the books follow her calendar, not the server's.</summary>
public static class BooksClock
{
    public static DateOnly Today() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
            DateTime.UtcNow, OperatingSystem.IsWindows() ? "Israel Standard Time" : "Asia/Jerusalem"));
}
