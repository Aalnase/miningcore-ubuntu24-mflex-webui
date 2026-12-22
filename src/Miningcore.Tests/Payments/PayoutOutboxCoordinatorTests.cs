using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Payments;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Payments;

public class PayoutOutboxCoordinatorTests
{
    private static readonly string TxId = new('a', 64);
    private static readonly string PaymentGeneration = new('e', 64);
    private static readonly DateTime ReservationUpdated = new(2026, 7, 31, 20, 0, 0, DateTimeKind.Utc);

    private static PayoutBroadcastClaim Claim() =>
        new(new string('c', 64), 1, DateTime.UtcNow.AddMinutes(5));

    [Fact]
    public async Task BroadcastAsync_NewIntent_PersistsBeforeRpcAndRecordsTransaction()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        var prepared = false;
        var broadcasting = false;
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                prepared = true;
                return PayoutOutboxPrepareResult.Inserted;
            });
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutSideEffectIdentity>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                broadcasting = true;
                return Claim();
            });
        var sut = new PayoutOutboxCoordinator(cf, repo);

        var result = await sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ =>
        {
            Assert.True(prepared);
            Assert.True(broadcasting);
            return Task.FromResult(TxId);
        }, CancellationToken.None);

        Assert.Equal(PayoutOutboxStatus.Broadcast, result.Status);
        Assert.Equal(TxId, result.TransactionId);
        Received.InOrder(() =>
        {
            _ = repo.BeginBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(),
                Arg.Any<CancellationToken>());
            _ = repo.CheckpointBroadcastCandidateAsync(con, Arg.Any<string>(), TxId,
                Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
            _ = repo.MarkBroadcastAsync(con, Arg.Any<string>(), TxId,
                Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        });
        await repo.Received(1).MarkBroadcastAsync(con, Arg.Any<string>(), TxId,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
    }

    [Theory]
    [InlineData(PayoutOutboxPrepareResult.ExistingBroadcasting, PayoutOutboxStatus.Broadcasting)]
    [InlineData(PayoutOutboxPrepareResult.ExistingBroadcast, PayoutOutboxStatus.Broadcast)]
    [InlineData(PayoutOutboxPrepareResult.ExistingCompleted, PayoutOutboxStatus.Completed)]
    [InlineData(PayoutOutboxPrepareResult.ExistingUnknown, PayoutOutboxStatus.Unknown)]
    public async Task BroadcastAsync_UncertainOrSentIntent_DoesNotCallRpc(
        PayoutOutboxPrepareResult existing, PayoutOutboxStatus expected)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(existing);
        repo.GetTransactionIdAsync(con, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(TxId);
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var called = false;

        var result = await sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ =>
        {
            called = true;
            return Task.FromResult("must-not-send");
        }, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        if(expected is PayoutOutboxStatus.Broadcast or PayoutOutboxStatus.Completed)
            Assert.Equal(TxId, result.TransactionId);
        Assert.False(called);
    }

    [Fact]
    public async Task BroadcastAsync_RpcFailure_MarksUnknownAndRethrows()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>())
            .Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutSideEffectIdentity>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo);

        await Assert.ThrowsAsync<TimeoutException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')),
            _ => throw new TimeoutException("daemon timeout"), CancellationToken.None));

        await repo.Received(1).MarkUnknownAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("not-a-transaction-id")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa ")]
    public async Task BroadcastAsync_NonCanonicalSuccessfulRpcResult_MarksUnknownAndNeverFinalizes(
        string rpcResult)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ => Task.FromResult(rpcResult),
            CancellationToken.None));

        await repo.Received(1).MarkUnknownAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_PostClaimIdentityMismatch_TerminallyBlocksBeforeRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var probes = 0;
        var broadcastCalled = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(++probes == 1 ? Identity('1', '2', '3') : Identity('9', '2', '3')),
            _ =>
            {
                broadcastCalled = true;
                return Task.FromResult(TxId);
            }, CancellationToken.None));

        Assert.Equal(2, probes);
        Assert.False(broadcastCalled);
        await repo.Received(1).MarkIdentityMismatchAsync(con, Intent().BatchKey,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.DidNotReceive().MarkUnknownAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(),
            Arg.Any<CancellationToken>());
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_PreRpcIdentityProbeFailure_DoesNotFreezeAsUnknown()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var probes = 0;
        var broadcastCalled = false;

        await Assert.ThrowsAsync<TimeoutException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => ++probes == 1
                ? Task.FromResult(Identity('1', '2', '3'))
                : throw new TimeoutException("identity probe timeout before send"),
            _ =>
            {
                broadcastCalled = true;
                return Task.FromResult(TxId);
            }, CancellationToken.None));

        Assert.Equal(2, probes);
        Assert.False(broadcastCalled);
        await repo.DidNotReceive().BeginBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
        await repo.Received(1).ReleaseBroadcastClaimAsync(con, Intent().BatchKey,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.DidNotReceive().MarkUnknownAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(),
            Arg.Any<CancellationToken>());
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_ClaimLeaseExceedsTheBoundedWholeRpcChainBudget()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        TimeSpan observedLease = default;
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            observedLease = call.ArgAt<TimeSpan>(6);
            return Claim();
        });
        var sut = new PayoutOutboxCoordinator(cf, repo);

        await sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')),
            _ => Task.FromResult(TxId), CancellationToken.None);

        Assert.True(observedLease >= TimeSpan.FromMinutes(12),
            $"claim lease {observedLease} must exceed the bounded whole-RPC-chain budget plus margin");
    }

    [Fact]
    public async Task BroadcastAsync_WholeRpcChainBudgetExpiresBeforeLease_UnknownFreezesPromptly()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo,
            TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2));
        var neverReturns = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')),
            _ => neverReturns.Task, CancellationToken.None));

        await repo.Received(1).MarkUnknownAsync(con, Intent().BatchKey,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_TotalBudgetIncludesTheFirstIdentityProbeBeforeClaim()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        var sut = new PayoutOutboxCoordinator(cf, repo,
            TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(2));
        var neverReturns = new TaskCompletionSource<PayoutSideEffectIdentity>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => neverReturns.Task, _ => Task.FromResult(TxId), CancellationToken.None));

        await repo.DidNotReceive().TryClaimBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutSideEffectIdentity>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await repo.DidNotReceive().BeginBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_PostRpcIdentityMismatch_MarksUnknownAndNeverFinalizes()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var probes = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(++probes < 3 ? Identity('1', '2', '3') : Identity('9', '2', '3')),
            _ => Task.FromResult(TxId), CancellationToken.None));

        Assert.Equal(3, probes);
        await repo.Received(1).CheckpointBroadcastCandidateAsync(con, Intent().BatchKey, TxId,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.Received(1).MarkUnknownAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(),
            CancellationToken.None);
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_PostRpcIdentityProbeFailure_MarksUnknownAndNeverFinalizes()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var probes = 0;

        await Assert.ThrowsAsync<TimeoutException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => ++probes < 3
                ? Task.FromResult(Identity('1', '2', '3'))
                : throw new TimeoutException("identity probe timeout after send"),
            _ => Task.FromResult(TxId), CancellationToken.None));

        Assert.Equal(3, probes);
        await repo.Received(1).CheckpointBroadcastCandidateAsync(con, Intent().BatchKey, TxId,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.Received(1).MarkUnknownAsync(con, Arg.Any<string>(), Arg.Any<PayoutBroadcastClaim>(),
            CancellationToken.None);
        await repo.DidNotReceive().MarkBroadcastAsync(con, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_FinalizationFailureLeavesDurableCandidateForReconciliation()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(), Arg.Any<PayoutSideEffectIdentity>(),
            Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Claim());
        repo.MarkBroadcastAsync(con, Arg.Any<string>(), TxId, Arg.Any<PayoutBroadcastClaim>(),
            CancellationToken.None).Returns(_ => throw new InvalidOperationException("database unavailable"));
        var sut = new PayoutOutboxCoordinator(cf, repo);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ => Task.FromResult(TxId),
            CancellationToken.None));

        await repo.Received(1).CheckpointBroadcastCandidateAsync(con, Intent().BatchKey, TxId,
            Arg.Any<PayoutBroadcastClaim>(), CancellationToken.None);
        await repo.DidNotReceive().MarkUnknownAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutBroadcastClaim>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_MalformedPersistedTransactionId_IsNeverReturnedAsSent()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.ExistingBroadcast);
        repo.GetTransactionIdAsync(con, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("malformed");
        var sut = new PayoutOutboxCoordinator(cf, repo);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ => Task.FromResult(TxId), CancellationToken.None));
    }

    [Theory]
    [InlineData(PayoutOutboxStatus.Failed)]
    [InlineData(PayoutOutboxStatus.Prepared)]
    public async Task BroadcastAsync_ReservationClaimFailure_ReturnsDurableStateWithoutRpc(
        PayoutOutboxStatus durableStatus)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.Inserted);
        repo.TryClaimBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutSideEffectIdentity>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns((PayoutBroadcastClaim)null);
        repo.GetByBatchKeyAsync(con, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(
            new PayoutOutboxRecord("batch", "source", "pool", "MFLEX", [], Identity('1', '2', '3'),
                durableStatus, null, DateTime.UtcNow, DateTime.UtcNow));
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var called = false;

        var result = await sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ =>
        {
            called = true;
            return Task.FromResult("must-not-send");
        }, CancellationToken.None);

        Assert.Equal(durableStatus, result.Status);
        Assert.False(called);
        await repo.Received(1).GetByBatchKeyAsync(con, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BroadcastAsync_ConflictingIntent_FailsBeforeRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>())
            .Returns(PayoutOutboxPrepareResult.Conflict);
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('1', '2', '3')), _ =>
        {
            called = true;
            return Task.FromResult("must-not-send");
        }, CancellationToken.None));

        Assert.False(called);
    }

    [Fact]
    public void IntentKey_IsStableAcrossOutputOrder()
    {
        var now = DateTime.UtcNow;
        var first = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", new[]
        {
            new PayoutOutboxOutput("b", 2.5m),
            new PayoutOutboxOutput("a", 1m),
        }, Identity('1', '2', '3'), [new("b", 2.5m, now), new("a", 1m, now)],
            PaymentGeneration, now);
        var second = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", new[]
        {
            new PayoutOutboxOutput("a", 1.0m),
            new PayoutOutboxOutput("b", 2.500m),
        }, Identity('1', '2', '3'), [new("a", 1m, now), new("b", 2.5m, now)],
            PaymentGeneration, now.AddMinutes(1));

        Assert.Equal(first.BatchKey, second.BatchKey);
        Assert.Equal(new[] { "a", "b" }, Array.ConvertAll(first.Outputs, x => x.Address));
    }

    [Fact]
    public void IntentKey_ChangesForNewBalanceSnapshotWithSameOutputs()
    {
        var outputs = new[] { new PayoutOutboxOutput("address", 1m) };
        var reservations = new[] { new PayoutBalanceReservation("address", 1m, ReservationUpdated) };
        var first = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", outputs,
            Identity('1', '2', '3'), reservations, PaymentGeneration, DateTime.UtcNow);
        var second = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-2", outputs,
            Identity('1', '2', '3'), reservations, PaymentGeneration, DateTime.UtcNow);

        Assert.NotEqual(first.BatchKey, second.BatchKey);
    }

    [Fact]
    public void IntentKey_ChangesForNetworkDaemonOrWalletIdentity()
    {
        var outputs = new[] { new PayoutOutboxOutput("address", 1m) };
        var reservations = new[] { new PayoutBalanceReservation("address", 1m, ReservationUpdated) };
        var first = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", outputs,
            Identity('1', '2', '3'), reservations, PaymentGeneration, DateTime.UtcNow);
        var changedNetwork = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", outputs,
            Identity('4', '2', '3'), reservations, PaymentGeneration, DateTime.UtcNow);
        var changedDaemon = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", outputs,
            Identity('1', '4', '3'), reservations, PaymentGeneration, DateTime.UtcNow);
        var changedWallet = PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1", outputs,
            Identity('1', '2', '4'), reservations, PaymentGeneration, DateTime.UtcNow);

        Assert.NotEqual(first.BatchKey, changedNetwork.BatchKey);
        Assert.NotEqual(first.BatchKey, changedDaemon.BatchKey);
        Assert.NotEqual(first.BatchKey, changedWallet.BatchKey);
    }

    [Fact]
    public void IntentKey_ChangesForPaymentGenerationOrReservationVersion()
    {
        var output = new[] { new PayoutOutboxOutput("address", 1m) };
        var updated = DateTime.UtcNow;
        var first = PayoutOutboxIntent.Create("pool", "MFLEX", "snapshot", output,
            Identity('1', '2', '3'), [new("address", 1m, updated)], PaymentGeneration, updated);
        var changedGeneration = PayoutOutboxIntent.Create("pool", "MFLEX", "snapshot", output,
            Identity('1', '2', '3'), [new("address", 1m, updated)], new string('f', 64), updated);
        var changedReservation = PayoutOutboxIntent.Create("pool", "MFLEX", "snapshot", output,
            Identity('1', '2', '3'), [new("address", 1m, updated.AddTicks(1))], PaymentGeneration, updated);

        Assert.NotEqual(first.BatchKey, changedGeneration.BatchKey);
        Assert.NotEqual(first.BatchKey, changedReservation.BatchKey);
        Assert.Equal(PaymentGeneration, first.PaymentGeneration);
        Assert.Equal(updated, Assert.Single(first.Reservations).Updated);
    }

    [Theory]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa ")]
    public void SideEffectIdentity_RejectsNonCanonicalCryptographicIdentity(string value)
    {
        Assert.Throws<InvalidOperationException>(() =>
            PayoutSideEffectIdentity.Normalize(new(value, new string('2', 64), new string('3', 64))));
    }

    [Theory]
    [InlineData("EEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEEE")]
    [InlineData(" eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee")]
    [InlineData("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee ")]
    public void Intent_RejectsNonCanonicalPaymentGeneration(string generation)
    {
        Assert.Throws<InvalidOperationException>(() => PayoutOutboxIntent.Create("pool", "MFLEX", "snapshot",
            [new PayoutOutboxOutput("address", 1m)], Identity('1', '2', '3'),
            [new PayoutBalanceReservation("address", 1m, ReservationUpdated)], generation,
            DateTime.UtcNow));
    }

    [Fact]
    public async Task BroadcastAsync_IdentityMismatch_DurablyFailsBeforeRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IPayoutOutboxRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<PayoutOutboxIntent>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<CancellationToken>()).Returns(PayoutOutboxPrepareResult.ExistingPrepared);
        var sut = new PayoutOutboxCoordinator(cf, repo);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.BroadcastAsync(Intent(), Reservations(),
            _ => Task.FromResult(Identity('9', '2', '3')), _ =>
            {
                called = true;
                return Task.FromResult("must-not-send");
            }, CancellationToken.None));

        Assert.False(called);
        await repo.Received(1).MarkIdentityMismatchAsync(con, Intent().BatchKey,
            Arg.Any<CancellationToken>());
        await repo.DidNotReceive().TryClaimBroadcastAsync(con, Arg.Any<string>(),
            Arg.Any<PayoutSideEffectIdentity>(), Arg.Any<IReadOnlyList<PayoutBalanceReservation>>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void IntentCorrelationComment_ContainsExactBatchKey()
    {
        var intent = Intent();

        Assert.Equal($"Miningcore FB AuxPoW payout {intent.BatchKey}",
            intent.GetCorrelationComment("Miningcore FB AuxPoW payout"));
    }

    private static PayoutSideEffectIdentity Identity(char network, char daemon, char wallet) =>
        new(new string(network, 64), new string(daemon, 64), new string(wallet, 64));

    private static PayoutOutboxIntent Intent() => PayoutOutboxIntent.Create("pool", "MFLEX", "balance-snapshot-1",
        new[] { new PayoutOutboxOutput("mflex-address", 1.25m) }, Identity('1', '2', '3'),
        Reservations(), PaymentGeneration, DateTime.UtcNow);

    private static IReadOnlyList<PayoutBalanceReservation> Reservations() =>
        new[] { new PayoutBalanceReservation("mflex-address", 1.25m, ReservationUpdated) };

}
