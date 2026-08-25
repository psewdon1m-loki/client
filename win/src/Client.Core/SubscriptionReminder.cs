namespace Client.Core;

public sealed record SubscriptionReminder(
    string ConnectionId,
    DateOnly RenewalDate,
    string SubscriptionUrl);

public static class SubscriptionRenewalSchedule
{
    public static bool IsDueOn(DateOnly renewalDate, DateOnly candidateDate)
    {
        var dueDay = Math.Min(
            renewalDate.Day,
            DateTime.DaysInMonth(candidateDate.Year, candidateDate.Month));
        return candidateDate.Day == dueDay;
    }
}
