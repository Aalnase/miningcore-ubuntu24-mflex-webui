using System;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PayoutOutboxReconciliationServiceTests
{
    private static readonly string BatchKey = new('b', 64);
    private static readonly string TransactionId = new('a', 64);

    [Fact]
    public async Task ExecuteAsync_AuthenticatedWalletVerificationAttachesBroadcastByCas()
    {
        var (sut, repo, con, record) = Sut(PayoutOutboxStatus.Unknown);

        var result = await sut.ExecuteAsync(
            new PayoutOutboxReconciliationRequest
            {
                Action = "attach-verified-broadcast",
                BatchKey = BatchKey,
                ExpectedStatus = record.Status,
                ExpectedUpdated = record.Updated,
                TransactionId = TransactionId,
            }, CancellationToken.None);

        Assert.Contains(TransactionId, result);
        await repo.Received(1).AttachVerifiedBroadcastAsync(con, BatchKey, record.Status,
            record.Updated, TransactionId, "wallet-rpc-v1:proof", Arg.Any<string>(),
            Arg.Any<string>(), CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_DurableCandidateMustEqualOperatorTransactionIdBeforeWalletRpc()
    {
        var candidate = new string('c', 64);
        var (sut, repo, _, record) = Sut(PayoutOutboxStatus.Broadcasting, candidate);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(
            new PayoutOutboxReconciliationRequest
            {
                Action = "attach-verified-broadcast",
                BatchKey = BatchKey,
                ExpectedStatus = record.Status,
                ExpectedUpdated = record.Updated,
                TransactionId = TransactionId,
            }, CancellationToken.None));

        Assert.Contains("durable candidate", ex.Message);
        await repo.DidNotReceive().AttachVerifiedBroadcastAsync(Arg.Any<IDbConnection>(),
            Arg.Any<string>(), Arg.Any<PayoutOutboxStatus>(), Arg.Any<DateTime>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_AbandonmentRequiresExplicitDuplicateRiskAcceptance()
    {
        var (sut, repo, _, record) = Sut(PayoutOutboxStatus.Broadcasting);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(
            new PayoutOutboxReconciliationRequest
            {
                Action = "abandon-ambiguous-broadcast",
                BatchKey = BatchKey,
                ExpectedStatus = record.Status,
                ExpectedUpdated = record.Updated,
                AcceptDuplicateSendRisk = false,
            }, CancellationToken.None));

        Assert.Contains("duplicate-send risk", ex.Message);
        await repo.DidNotReceive().AbandonAmbiguousBroadcastAsync(Arg.Any<IDbConnection>(),
            Arg.Any<string>(), Arg.Any<PayoutOutboxStatus>(), Arg.Any<DateTime>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitCandidateFreeAbandonmentIsAuditedAndWarnsAboutFutureResend()
    {
        var (sut, repo, con, record) = Sut(PayoutOutboxStatus.Broadcasting);

        var result = await sut.ExecuteAsync(new PayoutOutboxReconciliationRequest
        {
            Action = "abandon-ambiguous-broadcast",
            BatchKey = BatchKey,
            ExpectedStatus = record.Status,
            ExpectedUpdated = record.Updated,
            AcceptDuplicateSendRisk = true,
        }, CancellationToken.None);

        Assert.Contains("future payout can duplicate", result);
        await repo.Received(1).AbandonAmbiguousBroadcastAsync(con, BatchKey, record.Status, record.Updated,
            "operator-explicit-duplicate-send-risk-acceptance-v1", Arg.Any<string>(),
            Arg.Any<string>(), CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitFailedBeforeBroadcastAbandonmentAllowsRetry()
    {
        var (sut, repo, con, record) = Sut(PayoutOutboxStatus.Failed);

        var result = await sut.ExecuteAsync(new PayoutOutboxReconciliationRequest
        {
            Action = "abandon-ambiguous-broadcast",
            BatchKey = BatchKey,
            ExpectedStatus = record.Status,
            ExpectedUpdated = record.Updated,
            AcceptDuplicateSendRisk = true,
        }, CancellationToken.None);

        Assert.Contains("future payout can duplicate", result);
        await repo.Received(1).AbandonAmbiguousBroadcastAsync(con, BatchKey, record.Status, record.Updated,
            "operator-explicit-duplicate-send-risk-acceptance-v1", Arg.Any<string>(),
            Arg.Any<string>(), CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitCandidateFreeUnknownAbandonmentAllowsRetry()
    {
        var (sut, repo, con, record) = Sut(PayoutOutboxStatus.Unknown);

        var result = await sut.ExecuteAsync(new PayoutOutboxReconciliationRequest
        {
            Action = "abandon-ambiguous-broadcast",
            BatchKey = BatchKey,
            ExpectedStatus = record.Status,
            ExpectedUpdated = record.Updated,
            AcceptDuplicateSendRisk = true,
        }, CancellationToken.None);

        Assert.Contains("future payout can duplicate", result);
        await repo.Received(1).AbandonAmbiguousBroadcastAsync(con, BatchKey, record.Status, record.Updated,
            "operator-explicit-duplicate-send-risk-acceptance-v1", Arg.Any<string>(),
            Arg.Any<string>(), CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_ChangedSnapshotFailsBeforeDisabledGate()
    {
        var (sut, _, _, record) = Sut(PayoutOutboxStatus.Unknown);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(
            new PayoutOutboxReconciliationRequest
            {
                Action = "attach-verified-broadcast",
                BatchKey = BatchKey,
                ExpectedStatus = record.Status,
                ExpectedUpdated = record.Updated.AddTicks(-1),
                TransactionId = TransactionId,
            }, CancellationToken.None));

        Assert.Contains("changed since operator verification", ex.Message);
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB")]
    public async Task ExecuteAsync_RejectsMalformedBatchKey(string batchKey)
    {
        var (sut, repo, _, _) = Sut(PayoutOutboxStatus.Unknown);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(
            new PayoutOutboxReconciliationRequest
            {
                Action = "attach-verified-broadcast",
                BatchKey = batchKey,
                ExpectedStatus = PayoutOutboxStatus.Unknown,
                ExpectedUpdated = DateTime.UtcNow,
                TransactionId = TransactionId,
            }, CancellationToken.None));

        Assert.Contains("64-character hex", ex.Message);
        await repo.DidNotReceive().GetByBatchKeyAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteFileAsync_RejectsDuplicateProperties()
    {
        var (sut, repo, _, _) = Sut(PayoutOutboxStatus.Unknown);
        using var request = new TempRequestFile($$"""
            {"Action":"reset-prepared","BatchKey":"{{BatchKey}}","ExpectedStatus":"Unknown",
             "ExpectedUpdated":"2026-07-28T20:00:00Z","NoBroadcastProof":"one",
             "NoBroadcastProof":"two"}
            """);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ExecuteFileAsync(request.Path, CancellationToken.None));

        Assert.Contains("Invalid reconciliation request file", ex.Message);
        await repo.DidNotReceive().GetByBatchKeyAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteFileAsync_RejectsUnknownProperties()
    {
        var (sut, repo, _, _) = Sut(PayoutOutboxStatus.Unknown);
        using var request = new TempRequestFile($$"""
            {"Action":"reset-prepared","BatchKey":"{{BatchKey}}","ExpectedStatus":"Unknown",
             "ExpectedUpdated":"2026-07-28T20:00:00Z","NoBroadcastProof":"one","Extra":"bad"}
            """);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ExecuteFileAsync(request.Path, CancellationToken.None));

        Assert.Contains("Invalid reconciliation request file", ex.Message);
        await repo.DidNotReceive().GetByBatchKeyAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteFileAsync_RejectsNumericExpectedStatus()
    {
        var (sut, repo, _, _) = Sut(PayoutOutboxStatus.Unknown);
        using var request = new TempRequestFile($$"""
            {"Action":"reset-prepared","BatchKey":"{{BatchKey}}","ExpectedStatus":4,
             "ExpectedUpdated":"2026-07-28T20:00:00Z","NoBroadcastProof":"one"}
            """);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.ExecuteFileAsync(request.Path, CancellationToken.None));

        Assert.Contains("Invalid reconciliation request file", ex.Message);
        await repo.DidNotReceive().GetByBatchKeyAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    private static (PayoutOutboxReconciliationService Sut, IPayoutOutboxRepository Repo,
        IDbConnection Con, PayoutOutboxRecord Record) Sut(PayoutOutboxStatus status,
        string candidateTransactionId = null)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        var verifier = Substitute.For<IPayoutOutboxBroadcastVerifier>();
        var updated = new DateTime(2026, 7, 28, 20, 0, 0, DateTimeKind.Utc);
        var record = new PayoutOutboxRecord(BatchKey, "source", "pool", "BTC",
            [new PayoutOutboxOutput("address", 1m)],
            new(new string('1', 64), new string('2', 64), new string('3', 64)), status, null,
            updated.AddMinutes(-1), updated)
        {
            Reservations = [new("address", 1m, updated.AddMinutes(-2))],
            PaymentGeneration = new string('e', 64),
            CandidateTransactionId = candidateTransactionId,
        };
        cf.OpenConnectionAsync().Returns(con);
        repo.GetByBatchKeyAsync(con, record.BatchKey, Arg.Any<CancellationToken>()).Returns(record);
        verifier.VerifyAsync(record, TransactionId, Arg.Any<CancellationToken>())
            .Returns("wallet-rpc-v1:proof");
        return (new PayoutOutboxReconciliationService(cf, repo, verifier), repo, con, record);
    }

    private sealed class TempRequestFile : IDisposable
    {
        public TempRequestFile(string content)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                $"miningcore-reconcile-{Guid.NewGuid():N}");
            File.WriteAllText(Path, content);
            File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        public string Path { get; }
        public void Dispose() => File.Delete(Path);
    }
}
