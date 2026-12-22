using System;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using NSubstitute;
using Xunit;

namespace Miningcore.Tests.Blockchain.Bitcoin;

public class AuxPowCandidateSubmitterTests
{
    private const string RecoveryClaimOwner = "recovery-instance";

    [Theory]
    [InlineData(true, AuxPowCandidateStatus.Accepted)]
    [InlineData(false, AuxPowCandidateStatus.Rejected)]
    [InlineData(null, AuxPowCandidateStatus.Unknown)]
    public async Task SubmitAsync_PersistsBeforeRpcAndStoresFinalStatus(bool? rpcResult, AuxPowCandidateStatus expected)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        repo.ClaimPreparedAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(1L);
        repo.SetClaimedStatusAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<long>(), Arg.Any<AuxPowCandidateStatus>(),
            Arg.Any<CancellationToken>()).Returns(true);
        cf.OpenConnectionAsync().Returns(con);
        var prepared = false;
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                prepared = true;
                return Task.FromResult(AuxPowCandidatePrepareResult.Inserted);
            });
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var candidate = Candidate();

        var status = await sut.SubmitAsync(candidate, (_, _, _) =>
        {
            Assert.True(prepared);
            return Task.FromResult(rpcResult);
        }, NotKnown, CancellationToken.None);

        Assert.Equal(expected, status);
        await repo.Received(1).PrepareAsync(con, candidate, Arg.Any<CancellationToken>());
        await repo.Received(1).SetClaimedStatusAsync(con, candidate.OperationKey, Arg.Any<string>(), Arg.Any<long>(), expected,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, AuxPowCandidateStatus.Accepted)]
    [InlineData(null, AuxPowCandidateStatus.Unknown)]
    public async Task SubmitAsync_AfterFalseResult_ReconcilesKnownState(bool? known,
        AuxPowCandidateStatus expected)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        repo.ClaimPreparedAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(1L);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<AuxPowCandidateStatus>(),
            Arg.Any<CancellationToken>()).Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var checks = 0;
        var submitted = false;

        var status = await sut.SubmitAsync(Candidate(),
            (_, _, _) =>
            {
                submitted = true;
                return Task.FromResult<bool?>(false);
            },
            (_, _) => Task.FromResult(++checks == 1 ? (bool?) false : known),
            "auxpowhex", CancellationToken.None);

        Assert.True(submitted);
        Assert.Equal(2, checks);
        Assert.Equal(expected, status);
        await repo.Received(1).SetClaimedStatusAsync(con, Candidate().OperationKey, Arg.Any<string>(), Arg.Any<long>(), expected,
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, AuxPowCandidateStatus.Accepted)]
    [InlineData(null, AuxPowCandidateStatus.Unknown)]
    public async Task SubmitAsync_KnownOrAmbiguousBeforeBroadcast_DoesNotSubmit(bool? known,
        AuxPowCandidateStatus expected)
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        repo.ClaimPreparedAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(1L);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<AuxPowCandidateStatus>(),
            Arg.Any<CancellationToken>()).Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var submitted = false;

        var status = await sut.SubmitAsync(Candidate(), (_, _, _) =>
        {
            submitted = true;
            return Task.FromResult<bool?>(false);
        }, (_, _) => Task.FromResult(known), "auxpowhex", CancellationToken.None);

        Assert.False(submitted);
        Assert.Equal(expected, status);
    }

    [Fact]
    public async Task SubmitAsync_DoesNotCallRpcWhenPrepareFails()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns<Task<AuxPowCandidatePrepareResult>>(_ => throw new InvalidOperationException("table missing"));
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SubmitAsync(Candidate(), (_, _, _) =>
        {
            called = true;
            return Task.FromResult<bool?>(true);
        }, NotKnown, CancellationToken.None));

        Assert.False(called);
    }

    [Fact]
    public async Task SubmitAsync_IdenticalExistingCandidate_DoesNotSubmitAgain()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.ExistingAccepted);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var called = false;

        var status = await sut.SubmitAsync(Candidate(), (_, _, _) =>
        {
            called = true;
            return Task.FromResult<bool?>(true);
        }, NotKnown, CancellationToken.None);

        Assert.False(called);
        Assert.Equal(AuxPowCandidateStatus.Accepted, status);
        await repo.DidNotReceive().SetStatusAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(),
            Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitAsync_ConflictingExistingCandidate_FailsClosedBeforeRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Conflict);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SubmitAsync(Candidate(), (_, _, _) =>
        {
            called = true;
            return Task.FromResult<bool?>(true);
        }, NotKnown, CancellationToken.None));

        Assert.False(called);
    }

    [Fact]
    public async Task SubmitAsync_PayloadMismatch_FailsBeforePrepareAndRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var candidate = Candidate();
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SubmitAsync(candidate, (_, _, _) =>
        {
            called = true;
            return Task.FromResult<bool?>(true);
        }, NotKnown, "different-payload", CancellationToken.None));

        Assert.False(called);
        await repo.DidNotReceive().PrepareAsync(Arg.Any<IDbConnection>(), Arg.Any<AuxPowCandidate>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrepareAsync_NonCanonicalNetworkIdentity_FailsBeforeRepository()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var sut = new AuxPowCandidateSubmitter(cf, Substitute.For<IAuxPowCandidateRepository>());
        var candidate = Candidate("bad-network");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.PrepareAsync(candidate, candidate.AuxPowPayload, CancellationToken.None));
        await cf.DidNotReceive().OpenConnectionAsync();
    }

    [Fact]
    public async Task RecoverAsync_NonCanonicalDaemonIdentity_FailsBeforeRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var sut = new AuxPowCandidateSubmitter(cf, Substitute.For<IAuxPowCandidateRepository>());
        var candidate = Candidate(null, "bad-daemon");
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.RecoverAsync(candidate,
            (_, _) =>
            {
                called = true;
                return Task.FromResult<bool?>(true);
            }, RecoveryClaimOwner, CancellationToken.None));
        Assert.False(called);
    }

    [Fact]
    public async Task SubmitAsync_StatusWriteMiss_DoesNotReportAccepted()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        repo.ClaimPreparedAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(1L);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<AuxPowCandidateStatus>(),
            Arg.Any<CancellationToken>()).Returns(false);
        var sut = new AuxPowCandidateSubmitter(cf, repo);

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SubmitAsync(Candidate(),
            (_, _, _) => Task.FromResult<bool?>(true), NotKnown, CancellationToken.None));
    }

    [Fact]
    public async Task RecoverAsync_KnownBlock_MarksAcceptedWithoutResubmit()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), RecoveryClaimOwner, Arg.Any<long>(),
                Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var status = await sut.RecoverAsync(Candidate(), (_, _) => Task.FromResult<bool?>(true),
            RecoveryClaimOwner, CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Accepted, status);
    }

    [Fact]
    public async Task RecoverAsync_UnknownDaemonState_DoesNotResubmit()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), RecoveryClaimOwner, Arg.Any<long>(),
                Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var status = await sut.RecoverAsync(Candidate(), (_, _) => Task.FromResult<bool?>(null),
            RecoveryClaimOwner, CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Unknown, status);
    }

    [Fact]
    public async Task RecoverAsync_NotKnown_FreezesWithoutResubmit()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), RecoveryClaimOwner, Arg.Any<long>(),
                Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var status = await sut.RecoverAsync(Candidate(), (_, _) => Task.FromResult<bool?>(false),
            RecoveryClaimOwner, CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Unknown, status);
        await repo.Received(1).SetClaimedStatusAsync(con, Candidate().OperationKey, RecoveryClaimOwner,
            Arg.Any<long>(), AuxPowCandidateStatus.Unknown, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoverAsync_ChildOnlyCandidate_RemainsFrozenWithoutChainAcceptance()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.SetClaimedStatusAsync(con, Arg.Any<string>(), RecoveryClaimOwner, Arg.Any<long>(),
                Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var status = await sut.RecoverAsync(Candidate(), NotKnown, RecoveryClaimOwner,
            CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Unknown, status);
    }

    [Fact]
    public async Task RecoverAsync_NotKnown_DoesNotPerformASecondProbeOrSubmit()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.SetClaimedStatusAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(), RecoveryClaimOwner, Arg.Any<long>(),
            Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>()).Returns(true);
        var checks = 0;

        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var status = await sut.RecoverAsync(Candidate(),
            (_, _) => Task.FromResult<bool?>(++checks == 1 ? false : true), RecoveryClaimOwner,
            CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Unknown, status);
        Assert.Equal(1, checks);
        await repo.Received(1).SetClaimedStatusAsync(con, Candidate().OperationKey, RecoveryClaimOwner, Arg.Any<long>(),
            AuxPowCandidateStatus.Unknown, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitAsync_ClaimsBeforeRpcAndFinalizesWithSameOwner()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        string claimedBy = null;
        repo.ClaimPreparedAsync(con, Candidate().OperationKey, Arg.Any<string>(),
                Arg.Is<TimeSpan>(x => x == TimeSpan.FromMinutes(5)),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                claimedBy = call.ArgAt<string>(2);
                return Task.FromResult<long?>(7L);
            });
        repo.SetClaimedStatusAsync(con, Candidate().OperationKey, Arg.Any<string>(), Arg.Any<long>(), AuxPowCandidateStatus.Accepted,
            Arg.Any<CancellationToken>()).Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo);

        var status = await sut.SubmitAsync(Candidate(), (_, _, _) =>
        {
            Assert.False(string.IsNullOrEmpty(claimedBy));
            return Task.FromResult<bool?>(true);
        }, NotKnown, CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Accepted, status);
        await repo.Received(1).SetClaimedStatusAsync(con, Candidate().OperationKey, claimedBy, Arg.Any<long>(),
            AuxPowCandidateStatus.Accepted, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitAsync_ClaimMissFailsClosedBeforeRpc()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        repo.ClaimPreparedAsync(con, Candidate().OperationKey, Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns((long?) null);
        var sut = new AuxPowCandidateSubmitter(cf, repo);
        var called = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.SubmitAsync(Candidate(), (_, _, _) =>
        {
            called = true;
            return Task.FromResult<bool?>(true);
        }, NotKnown, CancellationToken.None));

        Assert.False(called);
        await repo.DidNotReceive().SetClaimedStatusAsync(Arg.Any<IDbConnection>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<AuxPowCandidateStatus>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitAsync_PostCheckTimeoutReleasesClaimAsUnknown()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        repo.ClaimPreparedAsync(con, Candidate().OperationKey, Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(1L);
        repo.SetClaimedStatusAsync(con, Candidate().OperationKey, Arg.Any<string>(), Arg.Any<long>(), AuxPowCandidateStatus.Unknown,
            Arg.Any<CancellationToken>()).Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo, TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(25));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.SubmitAsync(Candidate(),
            (_, _, _) => Task.FromResult<bool?>(false),
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return false;
            }, CancellationToken.None));

        await repo.Received(1).SetClaimedStatusAsync(con, Candidate().OperationKey, Arg.Any<string>(),
            Arg.Any<long>(), AuxPowCandidateStatus.Unknown, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoverAsync_OperationTimeoutReleasesClaimAsUnknown()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        cf.OpenConnectionAsync().Returns(con);
        repo.SetClaimedStatusAsync(con, Candidate().OperationKey, RecoveryClaimOwner, Arg.Any<long>(),
            AuxPowCandidateStatus.Unknown, Arg.Any<CancellationToken>()).Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo, TimeSpan.FromSeconds(1),
            TimeSpan.FromMilliseconds(25));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.RecoverAsync(Candidate(),
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return false;
            }, RecoveryClaimOwner, CancellationToken.None));

        await repo.Received(1).SetClaimedStatusAsync(con, Candidate().OperationKey, RecoveryClaimOwner, Arg.Any<long>(),
            AuxPowCandidateStatus.Unknown, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubmitAsync_RenewsClaimWhileRpcIsInFlight()
    {
        var cf = Substitute.For<IConnectionFactory>();
        var con = Substitute.For<IDbConnection>();
        var repo = Substitute.For<IAuxPowCandidateRepository>();
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cf.OpenConnectionAsync().Returns(con);
        repo.PrepareAsync(con, Arg.Any<AuxPowCandidate>(), Arg.Any<CancellationToken>())
            .Returns(AuxPowCandidatePrepareResult.Inserted);
        repo.ClaimPreparedAsync(con, Candidate().OperationKey, Arg.Any<string>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(1L);
        repo.RenewClaimAsync(con, Candidate().OperationKey, Arg.Any<string>(), 1L, Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>()).Returns(_ =>
            {
                renewed.TrySetResult();
                return true;
            });
        repo.SetClaimedStatusAsync(con, Candidate().OperationKey, Arg.Any<string>(), 1L,
            AuxPowCandidateStatus.Accepted, Arg.Any<CancellationToken>()).Returns(true);
        var sut = new AuxPowCandidateSubmitter(cf, repo, TimeSpan.FromMilliseconds(600),
            TimeSpan.FromMilliseconds(500));

        var status = await sut.SubmitAsync(Candidate(), (_, _, _) => Task.FromResult<bool?>(false),
            async (_, ct) =>
            {
                await renewed.Task.WaitAsync(ct);
                return true;
            }, Candidate().AuxPowPayload, CancellationToken.None);

        Assert.Equal(AuxPowCandidateStatus.Accepted, status);
        await repo.Received().RenewClaimAsync(con, Candidate().OperationKey, Arg.Any<string>(), 1L,
            TimeSpan.FromMilliseconds(600), Arg.Any<CancellationToken>());
    }

    private static AuxPowCandidate Candidate(string auxiliaryNetworkId = null, string auxiliaryDaemonId = null) => new()
    {
        PoolId = "pool",
        ParentNetworkId = new string('c', 64),
        ParentDaemonId = new string('d', 64),
        AuxiliaryChain = "nmc",
        AuxiliaryChainId = 1,
        AuxiliaryNetworkId = auxiliaryNetworkId ?? new string('a', 64),
        AuxiliaryDaemonId = auxiliaryDaemonId ?? new string('b', 64),
        BlockHash = "abc",
        ParentBlockHash = "parent-abc",
        AuxPowPayload = "auxpowhex",
        AuxPowPayloadHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes("auxpowhex"))).ToLowerInvariant(),
        CoinbaseValue = 123,
        RewardSnapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-treasury"),
        ClaimGeneration = 7,
        Created = DateTime.UtcNow,
    };

    private static Task<bool?> NotKnown(string _, CancellationToken __) => Task.FromResult<bool?>(false);
}

