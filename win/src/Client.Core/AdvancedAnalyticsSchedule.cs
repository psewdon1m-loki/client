namespace Client.Core;

public static class AdvancedAnalyticsSchedule
{
    public static readonly TimeSpan LocalStartTime = TimeSpan.FromHours(5);
    public static readonly TimeSpan StartTolerance = TimeSpan.FromMinutes(15);

    public static DateTime NextLocalRun(DateTime localNow)
    {
        var candidate = localNow.Date + LocalStartTime;
        return candidate >= localNow ? candidate : candidate.AddDays(1);
    }

    public static bool IsWithinStartWindow(DateTime localNow, DateTime scheduledLocalTime)
    {
        return localNow >= scheduledLocalTime && localNow <= scheduledLocalTime + StartTolerance;
    }
}
