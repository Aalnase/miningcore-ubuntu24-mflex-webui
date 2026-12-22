using System;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Payments;
using Miningcore.Persistence.Model;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinPayoutHandlerOutboxTests
{
    private const string CorrelationComment = "Miningcore Payment batch-key";

    [Theory]
    [InlineData("30738.443262473520", 4, "30738.4432")]
    [InlineData("38965.051062473520", 4, "38965.0510")]
    [InlineData("1112.176549993380", 4, "1112.1765")]
    public void NormalizePayoutAmount_NeverExceedsLedgerBalance(string balance, int decimalPlaces,
        string expected)
    {
        var amount = decimal.Parse(balance, System.Globalization.CultureInfo.InvariantCulture);

        var result = BitcoinPayoutHandler.NormalizePayoutAmount(amount, decimalPlaces);

        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), result);
        Assert.True(result <= amount);
    }

    [Fact]
    public void CorrelateSendManyArgs_SetsStandardFeeSubtractComment()
    {
        var args = new object[] { string.Empty, new object(), 1, "generic", new[] { "address" } };

        var result = BitcoinPayoutHandler.CorrelateSendManyArgs(args, true, false,
            CorrelationComment);

        Assert.Same(args, result);
        Assert.Equal(CorrelationComment, result[3]);
    }

    [Fact]
    public void CorrelateSendManyArgs_SetsMasternodeFeeSubtractComment()
    {
        var args = new object[]
        {
            string.Empty, new object(), 1, false, "generic", new[] { "address" }, false, false,
        };

        var result = BitcoinPayoutHandler.CorrelateSendManyArgs(args, true, true,
            CorrelationComment);

        Assert.Same(args, result);
        Assert.Equal(CorrelationComment, result[4]);
    }

    [Fact]
    public void CorrelateSendManyArgs_AddsCommentWhenFeesAreNotSubtracted()
    {
        var account = string.Empty;
        var amounts = new object();
        var args = new object[] { account, amounts };

        var result = BitcoinPayoutHandler.CorrelateSendManyArgs(args, false, false,
            CorrelationComment);

        Assert.Equal(4, result.Length);
        Assert.Same(account, result[0]);
        Assert.Same(amounts, result[1]);
        Assert.Equal(1, result[2]);
        Assert.Equal(CorrelationComment, result[3]);
    }

    [Fact]
    public void CorrelateSendManyArgs_PreservesMasternodeAddLockedPositionWithoutFeeSubtraction()
    {
        var account = string.Empty;
        var amounts = new object();
        var args = new object[] { account, amounts };

        var result = BitcoinPayoutHandler.CorrelateSendManyArgs(args, false, true,
            CorrelationComment);

        Assert.Equal(5, result.Length);
        Assert.Same(account, result[0]);
        Assert.Same(amounts, result[1]);
        Assert.Equal(1, result[2]);
        Assert.Equal(false, result[3]);
        Assert.Equal(CorrelationComment, result[4]);
    }

    [Fact]
    public void ShouldCompleteOpenBatch_PreparedBatchIsResumedInsteadOfRejected()
    {
        var openBatch = Record(PayoutOutboxStatus.Prepared);

        Assert.False(BitcoinPayoutHandler.ShouldCompleteOpenBatch(openBatch, "BTC"));
    }

    [Fact]
    public void CreateOutboxIntent_PreparedBatchUsesStoredIdentityAndOutputs()
    {
        var openBatch = Record(PayoutOutboxStatus.Prepared);
        var changedOutputs = new[] { new PayoutOutboxOutput("address", 2m) };

        var result = BitcoinPayoutHandler.CreateOutboxIntent(openBatch, "pool", "BTC",
            "changed-source", changedOutputs, Identity('9', '9', '9'), openBatch.Reservations,
            openBatch.PaymentGeneration, DateTime.UtcNow);

        Assert.Equal(openBatch.BatchKey, result.BatchKey);
        Assert.Equal(openBatch.SourceKey, result.SourceKey);
        Assert.Same(openBatch.Outputs, result.Outputs);
        Assert.NotEqual(changedOutputs[0].Amount, result.Outputs[0].Amount);
        Assert.Same(openBatch.Reservations, result.Reservations);
        Assert.Equal(openBatch.PaymentGeneration, result.PaymentGeneration);
    }

    [Fact]
    public void CreateOutboxIntent_PreparedBatchSurvivesProcessGenerationChangeBeforeAnyRpc()
    {
        var openBatch = Record(PayoutOutboxStatus.Prepared);
        var restartedProcessGeneration = new string('f', 64);

        var result = BitcoinPayoutHandler.CreateOutboxIntent(openBatch, "pool", "BTC",
            "changed-source", [new PayoutOutboxOutput("address", 2m)], Identity('9', '9', '9'),
            openBatch.Reservations, restartedProcessGeneration, DateTime.UtcNow);

        Assert.Equal(openBatch.BatchKey, result.BatchKey);
        Assert.Equal(openBatch.PaymentGeneration, result.PaymentGeneration);
    }

    [Fact]
    public void CreateRecoveryReservations_PreparedBatchUsesOnlyPersistedReservations()
    {
        var openBatch = Record(PayoutOutboxStatus.Prepared);
        Balance[] changedBalances =
        [
            new() { Address = "address", Amount = 9m, Updated = DateTime.UtcNow.AddHours(1) },
        ];

        var result = PayoutOutboxRecoveryPolicy.CreateReservations(openBatch, changedBalances,
            DateTime.UtcNow.AddHours(2));

        Assert.Same(openBatch.Reservations, result);
        Assert.Equal(1m, result[0].Amount);
    }

    [Fact]
    public void CreateRecoveryReservations_MissingCurrentBalanceStillReachesRepositoryCas()
    {
        var updated = DateTime.UtcNow;
        PayoutOutboxOutput[] outputs = [new("missing", 1m)];

        var result = PayoutOutboxRecoveryPolicy.CreateReservations(outputs, [], updated);

        var reservation = Assert.Single(result);
        Assert.Equal("missing", reservation.Address);
        Assert.Equal(1m, reservation.Amount);
        Assert.Equal(updated, reservation.Updated);
    }

    [Fact]
    public void CreateRecoveryReservations_InsufficientCurrentBalancePreservesCurrentCasVersion()
    {
        var updated = DateTime.UtcNow;
        PayoutOutboxOutput[] outputs = [new("miner", 2m)];
        Balance[] balances = [new() { Address = "miner", Amount = 1m, Updated = updated }];

        var reservation = Assert.Single(
            PayoutOutboxRecoveryPolicy.CreateReservations(outputs, balances, updated.AddDays(-1)));

        Assert.Equal(updated, reservation.Updated);
        Assert.Equal(2m, reservation.Amount);
    }

    [Fact]
    public void ShouldCompleteOpenBatch_UnknownBatchRemainsBlocked()
    {
        var openBatch = Record(PayoutOutboxStatus.Unknown);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutHandler.ShouldCompleteOpenBatch(openBatch, "BTC"));

        Assert.Contains("requires reconciliation (Unknown)", ex.Message);
    }

    [Fact]
    public void ShouldCompleteOpenBatch_BroadcastRequiresTransactionId()
    {
        var openBatch = Record(PayoutOutboxStatus.Broadcast);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutHandler.ShouldCompleteOpenBatch(openBatch, "BTC"));

        Assert.Contains("requires reconciliation (Broadcast)", ex.Message);
    }

    private static PayoutSideEffectIdentity Identity(char network, char daemon, char wallet) =>
        new(new string(network, 64), new string(daemon, 64), new string(wallet, 64));

    private static PayoutOutboxRecord Record(PayoutOutboxStatus status, string transactionId = null) => new(
        "batch-key", "source-key", "pool", "BTC",
        [new PayoutOutboxOutput("address", 1m)], Identity('1', '2', '3'), status, transactionId,
        DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow)
    {
        Reservations = [new("address", 1m, DateTime.UtcNow.AddMinutes(-2))],
        PaymentGeneration = new string('e', 64),
    };
}
