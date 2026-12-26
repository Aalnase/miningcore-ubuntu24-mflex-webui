using System;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Payments;
using Newtonsoft.Json;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PayoutScheduleTests
{
    private static readonly BitcoinPoolPaymentProcessingConfigExtra Slots =
        JsonConvert.DeserializeObject<BitcoinPoolPaymentProcessingConfigExtra>(
            """{"payoutOutboxEnabled":true,"payoutIntervalHours":4}""");

    private static bool Due(DateTime now, DateTime? completed) =>
        Slots.IsPayoutDue(now, completed);

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(16)]
    [InlineData(20)]
    public void FourHourSlots_OnlyOpenForFirstFifteenMinutesEvenOnStartup(int hour)
    {
        Assert.True(Slots.HasPayoutSchedule());
        var start = new DateTime(2026, 7, 2, hour, 0, 0, DateTimeKind.Utc);
        Assert.False(Due(start.AddTicks(-1), null));
        Assert.True(Due(start, null));
        Assert.True(Due(start.AddMinutes(15).AddTicks(-1), null));
        Assert.False(Due(start.AddMinutes(15), null));
        Assert.False(Due(start.AddHours(2), start.AddDays(-2)));
    }

    [Fact]
    public void FourHourSlots_DailyCompletionCountsOnlyInItsSlot()
    {
        var start = new DateTime(2026, 7, 2, 20, 0, 0, DateTimeKind.Utc);
        Assert.False(Due(start.AddMinutes(10), start));
        Assert.False(Due(start.AddMinutes(10), start.AddMinutes(5)));
        Assert.False(Due(start, start.AddMinutes(1)));
        Assert.True(Due(start.AddHours(4), start.AddHours(3).AddMinutes(57)));
    }

    [Fact]
    public void FourHourSlots_TenMinutePollCompletesOncePerSlotRegardlessOfPhase()
    {
        var midnight = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);
        for(var phase = 0; phase < 600; phase++)
        {
            DateTime? last = null;
            var count = 0;
            for(var now = midnight.AddSeconds(phase); now < midnight.AddDays(1); now = now.AddSeconds(600))
            {
                if(!Due(now, last))
                    continue;

                Assert.Equal(count * 4, now.Hour);
                last = now;
                count++;
            }
            Assert.Equal(6, count);
        }
    }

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
