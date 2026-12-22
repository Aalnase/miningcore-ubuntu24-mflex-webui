using System;
using Miningcore.Payments;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PayoutScheduleTests
{
    [Fact]
    public void IsDue_WithoutPreviousCompletion_IsImmediate()
    {
        Assert.True(PayoutSchedule.IsDue(DateTime.UtcNow, null, 7));
    }

    [Fact]
    public void IsDue_BeforeFullInterval_IsFalse()
    {
        var last = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

        Assert.False(PayoutSchedule.IsDue(last.AddDays(7).AddTicks(-1), last, 7));
    }

    [Fact]
    public void IsDue_AtFullInterval_IsTrue()
    {
        var last = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);

        Assert.True(PayoutSchedule.IsDue(last.AddDays(7), last, 7));
    }

    [Fact]
    public void IsDue_ZeroInterval_IsAlwaysTrue()
    {
        var now = DateTime.UtcNow;

        Assert.True(PayoutSchedule.IsDue(now, now, 0));
    }

    [Fact]
    public void IsDue_NegativeInterval_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PayoutSchedule.IsDue(DateTime.UtcNow, null, -1));
    }
}
