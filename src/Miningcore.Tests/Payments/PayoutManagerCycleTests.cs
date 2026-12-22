using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Miningcore.Configuration;
using Miningcore.Messaging;
using Miningcore.Mining;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Repositories;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PayoutManagerCycleTests
{
    [Fact]
    public async Task ProcessPoolsAsync_ObservesIntentionallyDisabledHealthPool()
    {
        var pool = CreatePool("fb", paymentEnabled: false);
        var sut = CreateManager(pool.Config);
        sut.AttachPool(pool);

        var result = await sut.ProcessPoolsAsync(CancellationToken.None);

        Assert.True(result.Completed);
        Assert.Equal(new[] { "fb" }, result.ObservedPoolIds);
    }

    [Fact]
    public async Task ProcessPoolsAsync_DoesNotCompleteOrObservePoolThatThrows()
    {
        var pool = CreatePool("fb", paymentEnabled: true);
        var sut = CreateManager(pool.Config);
        sut.AttachPool(pool);

        var result = await sut.ProcessPoolsAsync(CancellationToken.None);

        Assert.False(result.Completed);
        Assert.Empty(result.ObservedPoolIds);
    }

    [Fact]
    public async Task ProcessPoolsAsync_DoesNotCompleteWhenEnabledPoolNeverComesOnline()
    {
        var onlinePool = CreatePool("fb", paymentEnabled: false);
        var sut = CreateManager(onlinePool.Config,
            new PoolConfig
            {
                Id = "mflex",
                Enabled = true,
                PaymentProcessing = new PoolPaymentProcessingConfig { Enabled = false },
            });
        sut.AttachPool(onlinePool);

        var result = await sut.ProcessPoolsAsync(CancellationToken.None);

        Assert.False(result.Completed);
        Assert.Equal(new[] { "fb" }, result.ObservedPoolIds);
    }

    private static PayoutManager CreateManager(params PoolConfig[] configuredPools) => new(
        Substitute.For<IComponentContext>(),
        Substitute.For<IConnectionFactory>(),
        Substitute.For<IBlockRepository>(),
        Substitute.For<IShareRepository>(),
        Substitute.For<IBalanceRepository>(),
        new ClusterConfig
        {
            PaymentProcessing = new ClusterPaymentProcessingConfig
            {
                Enabled = true,
                Interval = 60,
            },
            Pools = configuredPools,
        },
        Substitute.For<IMessageBus>());

    private static IMiningPool CreatePool(string id, bool paymentEnabled)
    {
        var pool = Substitute.For<IMiningPool>();
        pool.Config.Returns(new PoolConfig
        {
            Id = id,
            Enabled = true,
            PaymentProcessing = new PoolPaymentProcessingConfig
            {
                Enabled = paymentEnabled,
            },
        });
        return pool;
    }
}
