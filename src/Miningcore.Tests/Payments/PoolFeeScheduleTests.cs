using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Blockchain.Bitcoin.Configuration;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Miningcore.Time;
using NLog;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PoolFeeScheduleTests
{
    private static readonly DateTime Cutover = new(2026, 12, 23, 1, 0, 0, DateTimeKind.Utc);

    private static RewardRecipient Recipient(decimal pct, decimal? previous = null, DateTime? from = null) =>
        new() { Address = "pool", Percentage = pct, PreviousPercentage = previous, PercentageEffectiveFrom = from };

    [Fact]
    public void WithoutSchedule_CurrentPercentageAlwaysApplies()
    {
        Assert.Equal(1.0m, PoolFeeSchedule.RecipientPercentage(Recipient(1.0m), Cutover.AddYears(-1)));
    }

    [Fact]
    public void BlockFoundBeforeCutover_KeepsPreviousPercentage()
    {
        var r = Recipient(1.0m, 0.7m, Cutover);

        Assert.Equal(0.7m, PoolFeeSchedule.RecipientPercentage(r, Cutover.AddSeconds(-1)));
    }

    [Fact]
    public void BlockFoundAtOrAfterCutover_UsesNewPercentage()
    {
        var r = Recipient(1.0m, 0.7m, Cutover);

        Assert.Equal(1.0m, PoolFeeSchedule.RecipientPercentage(r, Cutover));
        Assert.Equal(1.0m, PoolFeeSchedule.RecipientPercentage(r, Cutover.AddDays(3)));
    }

    [Fact]
    public void UnspecifiedKindTimestampsAreTreatedAsUtc()
    {
        var r = Recipient(1.0m, 0.7m, Cutover);
        var justBefore = DateTime.SpecifyKind(Cutover.AddMinutes(-1), DateTimeKind.Unspecified);

        Assert.Equal(0.7m, PoolFeeSchedule.RecipientPercentage(r, justBefore));
    }

    [Fact]
    public void CutoverWithoutPreviousPercentage_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PoolFeeSchedule.RecipientPercentage(Recipient(1.0m, null, Cutover), Cutover.AddDays(-1)));
    }

    [Theory]
    [InlineData(null, null, 0, 0)]          // no FB fee configured: legacy full credit
    [InlineData(1.0, null, 0, 1.0)]         // fee without cutover applies to every candidate
    [InlineData(1.0, "2026-12-23T01:00:00Z", -60, 0)]
    [InlineData(1.0, "2026-12-23T01:00:00Z", 0, 1.0)]
    [InlineData(1.0, "2026-12-23T01:00:00Z", 60, 1.0)]
    public void FbFeePercent_DependsOnCandidateCreation(double? fee, string from, int offsetSeconds, double expected)
    {
        var cfg = new FbFirstPayoutConfig
        {
            PoolFeePercent = fee is null ? null : (decimal) fee.Value,
            PoolFeeEffectiveFrom = from is null ? null : DateTime.Parse(from, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal),
        };

        Assert.Equal((decimal) expected, PoolFeeSchedule.FbFeePercent(cfg, Cutover.AddSeconds(offsetSeconds)));
    }

    [Theory]
    [InlineData(2_500_000_000L, 0, 25.0)]
    [InlineData(2_500_000_000L, 1.0, 24.75)]
    [InlineData(2_500_000_001L, 1.0, 24.75000000)]   // 24.7500000099 -> floored to whole satoshis
    [InlineData(1L, 1.0, 0)]
    public void FbNetCoins_FloorsToWholeSatoshis(long satoshis, double fee, double expected)
    {
        Assert.Equal((decimal) expected, PoolFeeSchedule.FbNetCoins(satoshis, (decimal) fee));
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(100)]
    [InlineData(150)]
    public void FbNetCoins_RejectsInvalidFee(double fee)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PoolFeeSchedule.FbNetCoins(100_000_000L, (decimal) fee));
    }

    private sealed class TestPayoutHandler : PayoutHandlerBase
    {
        public TestPayoutHandler(IBalanceRepository balances, PoolConfig pool) : base(
            Substitute.For<IConnectionFactory>(), Substitute.For<IMapper>(), Substitute.For<IShareRepository>(),
            Substitute.For<IBlockRepository>(), balances, Substitute.For<IPaymentRepository>(),
            Substitute.For<IMasterClock>(), Substitute.For<IMessageBus>())
        {
            poolConfig = pool;
            logger = LogManager.GetLogger("test");
        }

        protected override string LogCategory => "test";
    }

    [Theory]
    [InlineData(-1, 99.3)]   // found one minute before the cutover: old 0.7 %
    [InlineData(1, 99.0)]    // found after the cutover: new 1 %
    public async Task BlockRewardRemainder_UsesFeeAtBlockCreation(int minutesFromCutover, double expectedMinerShare)
    {
        var balances = Substitute.For<IBalanceRepository>();
        var pool = new PoolConfig
        {
            Id = "mflex", Address = "poolwallet",
            RewardRecipients = new[] { new RewardRecipient { Address = "poolwallet", Percentage = 1.0m, PreviousPercentage = 0.7m, PercentageEffectiveFrom = Cutover } },
        };
        var handler = new TestPayoutHandler(balances, pool);
        var block = new Block { Reward = 100m, BlockHeight = 1, Created = Cutover.AddMinutes(minutesFromCutover) };

        var remaining = await handler.UpdateBlockRewardBalancesAsync(Substitute.For<IDbConnection>(),
            Substitute.For<IDbTransaction>(), null, block, CancellationToken.None);

        Assert.Equal((decimal) expectedMinerShare, remaining);
        // fee to the pool's own wallet is never credited as a balance
        await balances.DidNotReceiveWithAnyArgs().AddAmountAsync(default, default, default, default, default, default);
    }
}
