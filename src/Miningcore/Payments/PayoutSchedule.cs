namespace Miningcore.Payments;

public static class PayoutSchedule
{
    public static bool IsDue(DateTime now, DateTime? lastCompleted, int intervalDays)
    {
        if(intervalDays < 0)
            throw new ArgumentOutOfRangeException(nameof(intervalDays));

        return intervalDays == 0 || !lastCompleted.HasValue ||
            now >= lastCompleted.Value.AddDays(intervalDays);
    }
}
