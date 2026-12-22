using System;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Configuration;
using Miningcore.Payments;
using Miningcore.Persistence.Model;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class FbPayoutPolicyTests
{
    [Fact]
    public void MinimumPayout_IsExactlyOneCoin()
    {
        Assert.Equal(1m, FbPayoutPolicy.MinimumPayout);
    }

    [Fact]
    public void IsPaymentProcessingEnabled_TracksRuntimeMutations()
    {
        var pool = new PoolConfig
        {
            Enabled = true,
            PaymentProcessing = new PoolPaymentProcessingConfig { Enabled = false },
        };

        Assert.False(FbPayoutPolicy.IsPaymentProcessingEnabled(pool));

        pool.PaymentProcessing.Enabled = true;
        Assert.True(FbPayoutPolicy.IsPaymentProcessingEnabled(pool));

        pool.PaymentProcessing.Enabled = false;
        Assert.False(FbPayoutPolicy.IsPaymentProcessingEnabled(pool));
    }

    [Fact]
    public async Task Disable_WaitsForAuthorizedOperationAndRejectsLaterOperations()
    {
        var config = new PoolPaymentProcessingConfig { Enabled = true };

        Assert.True(config.TryCaptureExecutionGeneration(out var generation));
        Assert.True(config.TryAcquireExecutionLease(generation, out var lease));

        var disableStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disable = Task.Run(() =>
        {
            disableStarted.SetResult();
            config.Enabled = false;
        });

        await disableStarted.Task;
        await Task.Delay(50);

        Assert.False(disable.IsCompleted);
        Assert.False(config.TryAcquireExecutionLease(generation, out _));

        lease.Dispose();
        await disable.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(config.Enabled);
        Assert.False(config.TryAcquireExecutionLease(generation, out _));
    }

    [Fact]
    public void DisableReenable_RejectsWorkFromPreviousGeneration()
    {
        var config = new PoolPaymentProcessingConfig { Enabled = true };
        Assert.True(config.TryCaptureExecutionGeneration(out var staleGeneration));

        config.Enabled = false;
        config.Enabled = true;

        Assert.False(config.TryAcquireExecutionLease(staleGeneration, out _));
        Assert.True(config.TryCaptureExecutionGeneration(out var currentGeneration));
        Assert.NotEqual(staleGeneration, currentGeneration);
        Assert.True(config.TryAcquireExecutionLease(currentGeneration, out var lease));
        lease.Dispose();
    }

    [Fact]
    public void PaymentProcessingGenerationId_ChangesAcrossReenableAndProcessInstances()
    {
        var first = new PoolPaymentProcessingConfig { Enabled = true };
        Assert.True(first.TryCaptureExecutionGeneration(out var generation, out var initialId));
        Assert.Matches("^[0-9a-f]{64}$", initialId);

        first.Enabled = false;
        first.Enabled = true;
        Assert.True(first.TryCaptureExecutionGeneration(out var nextGeneration, out var nextId));
        Assert.NotEqual(generation, nextGeneration);
        Assert.NotEqual(initialId, nextId);

        var restarted = new PoolPaymentProcessingConfig { Enabled = true };
        Assert.True(restarted.TryCaptureExecutionGeneration(out _, out var restartedId));
        Assert.NotEqual(nextId, restartedId);
    }

    [Fact]
    public void PreparedFbOutboxSurvivesProcessGenerationChangeBeforeAnyRpc()
    {
        var updated = DateTime.UtcNow;
        var storedGeneration = new string('e', 64);
        var record = new PayoutOutboxRecord(new string('b', 64), "source", "pool:fb", "FB",
            [new PayoutOutboxOutput("miner", 1m)],
            new(new string('1', 64), new string('2', 64), new string('3', 64)),
            PayoutOutboxStatus.Prepared, null, updated.AddMinutes(-1), updated)
        {
            Reservations = [new("miner", 1m, updated.AddMinutes(-2))],
            PaymentGeneration = storedGeneration,
        };

        var intent = FbPayoutProcessor.CreateOutboxIntent(record, "pool:fb", "FB", "new-source",
            [new PayoutOutboxOutput("miner", 2m)], record.SideEffectIdentity, record.Reservations,
            new string('f', 64), updated.AddMinutes(1));

        Assert.Equal(record.BatchKey, intent.BatchKey);
        Assert.Equal(storedGeneration, intent.PaymentGeneration);
        Assert.Same(record.Outputs, intent.Outputs);
    }

    [Theory]
    [InlineData(MergeMiningPayoutMode.Fb, true)]
    [InlineData(MergeMiningPayoutMode.Dual, true)]
    [InlineData(MergeMiningPayoutMode.Mflex, false)]
    [InlineData(MergeMiningPayoutMode.LegacyMflex, false)]
    [InlineData(MergeMiningPayoutMode.Auto, false)]
    public void IsEligible_OnlyExplicitFbBearingSnapshots(MergeMiningPayoutMode mode, bool expected)
    {
        Assert.Equal(expected, FbPayoutPolicy.IsEligible(new RewardSnapshot(mode, "fb-address", "mflex-address")));
    }

    [Fact]
    public void IsEligible_MissingFbAddressFailsClosed()
    {
        Assert.False(FbPayoutPolicy.IsEligible(new RewardSnapshot(MergeMiningPayoutMode.Fb, null, "mflex-address")));
        Assert.False(FbPayoutPolicy.IsEligible(null));
    }

    [Theory]
    [InlineData(1, "0.00000001")]
    [InlineData(10000, "0.0001")]
    [InlineData(5000000000, "50")]
    public void ToCoins_IsExact(long satoshis, string expected)
    {
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            FbPayoutPolicy.ToCoins(satoshis));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ToCoins_RejectsNonPositiveRewards(long satoshis)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FbPayoutPolicy.ToCoins(satoshis));
    }

    [Fact]
    public void MatchesWalletReward_RequiresExactSatoshiAccounting()
    {
        Assert.True(FbPayoutPolicy.MatchesWalletReward(5_000_000_000, 50m));
        Assert.False(FbPayoutPolicy.MatchesWalletReward(5_000_000_000, 49.99999999m));
        Assert.False(FbPayoutPolicy.MatchesWalletReward(1, 0.000000014m));
        Assert.False(FbPayoutPolicy.MatchesWalletReward(0, 0m));
    }

    [Fact]
    public void HasCurrentCoverage_RejectsMissingPersistedRecipient()
    {
        PayoutOutboxOutput[] outputs = [new("miner-a", 1m), new("miner-b", 2m)];
        Balance[] balances = [new() { Address = "miner-a", Amount = 1m }];

        Assert.False(FbPayoutPolicy.HasCurrentCoverage(outputs, balances));
    }

    [Fact]
    public void HasCurrentCoverage_RejectsInsufficientPersistedAmount()
    {
        PayoutOutboxOutput[] outputs = [new("miner-a", 1m)];
        Balance[] balances = [new() { Address = "miner-a", Amount = 0.99999999m }];

        Assert.False(FbPayoutPolicy.HasCurrentCoverage(outputs, balances));
    }

    [Fact]
    public void HasCurrentCoverage_AcceptsExactPersistedAmounts()
    {
        PayoutOutboxOutput[] outputs = [new("miner-a", 1m), new("miner-b", 2m)];
        Balance[] balances =
        [
            new() { Address = "miner-a", Amount = 1m },
            new() { Address = "miner-b", Amount = 2m },
        ];

        Assert.True(FbPayoutPolicy.HasCurrentCoverage(outputs, balances));
    }
}
