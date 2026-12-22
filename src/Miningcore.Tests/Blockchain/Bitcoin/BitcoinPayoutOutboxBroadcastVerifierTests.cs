using System;
using System.Linq;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class BitcoinPayoutOutboxBroadcastVerifierTests
{
    private static readonly string TxId = new('a', 64);
    private static readonly string Comment = $"Miningcore Payment {new string('b', 64)}";

    [Fact]
    public void VerifyTransaction_ExactWalletSendMatchesEveryBoundOutput()
    {
        var evidence = BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(Transaction(
            ("miner-a", -1m), ("miner-b", -2m)), TxId, Comment,
            [new("miner-a", 1m), new("miner-b", 2m)], false);

        Assert.Contains("miner-a", evidence);
        Assert.Contains("miner-b", evidence);
    }

    [Fact]
    public void VerifyTransaction_FeeSubtractionMustExactlyEqualWalletFee()
    {
        var transaction = Transaction(("miner-a", -0.9999m), ("miner-b", -1.9999m));
        transaction["fee"] = -0.0002m;

        BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId, Comment,
            [new("miner-a", 1m), new("miner-b", 2m)], true);

        transaction["fee"] = -0.0003m;
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId, Comment,
                [new("miner-a", 1m), new("miner-b", 2m)], true));
    }

    [Fact]
    public void VerifyTransaction_FeeSubtractionMustMatchEveryRecipientsExactShare()
    {
        var skewed = Transaction(("miner-a", -0.9998m), ("miner-b", -2m));
        skewed["fee"] = -0.0002m;

        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(skewed, TxId, Comment,
                [new("miner-a", 1m), new("miner-b", 2m)], true));

        var notSubtracted = Transaction(("miner-a", -1m), ("miner-b", -2m));
        notSubtracted["fee"] = -0.0002m;
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(notSubtracted, TxId, Comment,
                [new("miner-a", 1m), new("miner-b", 2m)], true));
    }

    [Fact]
    public void VerifyTransaction_FeeSubtractionAssignsIndivisibleRemainderToFirstRecipient()
    {
        var transaction = Transaction(("miner-a", -0.99999997m), ("miner-b", -1.99999999m),
            ("miner-c", -2.99999999m));
        transaction["fee"] = -0.00000005m;

        BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId, Comment,
            [new("miner-a", 1m), new("miner-b", 2m), new("miner-c", 3m)], true);

        transaction["details"]![0]!["amount"] = -0.99999999m;
        transaction["details"]![1]!["amount"] = -1.99999997m;
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId, Comment,
                [new("miner-a", 1m), new("miner-b", 2m), new("miner-c", 3m)], true));
    }

    [Fact]
    public void VerifyTransaction_RejectsWrongBatchCommentOrUnexpectedRecipient()
    {
        var transaction = Transaction(("miner-a", -1m));
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId,
                $"Miningcore Payment {new string('c', 64)}", [new("miner-a", 1m)], false));

        transaction["details"] = JArray.FromObject(new[]
        {
            new { address = "miner-a", category = "send", amount = -1m },
            new { address = "attacker", category = "send", amount = -0.1m },
        });
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId, Comment,
                [new("miner-a", 1m)], false));
    }

    [Fact]
    public void VerifyTransaction_RejectsConflictedOrNonCanonicalTransactionIdentity()
    {
        var transaction = Transaction(("miner-a", -1m));
        transaction["confirmations"] = -1;
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction, TxId, Comment,
                [new("miner-a", 1m)], false));

        transaction["confirmations"] = 0;
        Assert.Throws<InvalidOperationException>(() =>
            BitcoinPayoutOutboxBroadcastVerifier.VerifyTransaction(transaction,
                new string('A', 64), Comment, [new("miner-a", 1m)], false));
    }

    private static JObject Transaction(params (string Address, decimal Amount)[] outputs) => new()
    {
        ["txid"] = TxId,
        ["comment"] = Comment,
        ["abandoned"] = false,
        ["confirmations"] = 0,
        ["trusted"] = true,
        ["walletconflicts"] = new JArray(),
        ["details"] = JArray.FromObject(outputs.Select(x => new
        {
            address = x.Address,
            category = "send",
            amount = x.Amount,
        })),
    };
}
