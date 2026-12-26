namespace Miningcore.Payments;

public static class PayoutSchedule
{
    // The master clock and PostgreSQL outbox timestamps are UTC (the latter may be Unspecified).
    public static bool IsFourHourSlotDue(DateTime now, DateTime? lastCompleted)
    {
        var start = now.Date.AddHours(now.Hour - now.Hour % 4);
        return now < start.AddMinutes(15) && (!lastCompleted.HasValue || lastCompleted.Value < start);
    }

    public static bool IsDue(DateTime now, DateTime? lastCompleted, int intervalDays)
    {
        if(intervalDays < 0)
            throw new ArgumentOutOfRangeException(nameof(intervalDays));

        return intervalDays == 0 || !lastCompleted.HasValue ||
            now >= lastCompleted.Value.AddDays(intervalDays);
    }
}
