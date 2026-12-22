using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;
using Xunit;
using Xunit.Sdk;

namespace Miningcore.Tests.Persistence.Postgres;

public class AuxPowCandidateRepositoryTests
{
    [Fact]
    public async Task Readiness_AcceptsFullyConstrainedSchema()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();

        Assert.True(await new AuxPowCandidateRepository().IsReadyAsync(con, CancellationToken.None));
    }

    [Fact]
    public async Task Readiness_RejectsEveryWeakenedAuxPowConstraint()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();

        var mutations = new[]
        {
            new ConstraintMutation("auxpow_candidates_status_check",
                "CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown') OR status = 'bogus')",
                "CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown'))"),
            new ConstraintMutation("auxpow_candidates_claim_consistent",
                "CHECK((claimowner IS NULL AND claimexpires IS NULL) OR " +
                    "(claimowner IS NOT NULL AND claimexpires IS NOT NULL AND " +
                    "status IN ('prepared', 'unknown', 'accepted', 'rejected')))",
                "CHECK((claimowner IS NULL AND claimexpires IS NULL) OR " +
                    "(claimowner IS NOT NULL AND claimexpires IS NOT NULL AND status IN ('prepared', 'unknown')))")
        };

        var repo = new AuxPowCandidateRepository();
        foreach(var mutation in mutations)
        {
            try
            {
                await con.ExecuteAsync($@"ALTER TABLE auxpow_candidates DROP CONSTRAINT {mutation.Name};
                    ALTER TABLE auxpow_candidates ADD CONSTRAINT {mutation.Name} {mutation.Weakened};");
                Assert.False(await repo.IsReadyAsync(con, CancellationToken.None),
                    $"Readiness accepted weakened constraint {mutation.Name}");
            }
            finally
            {
                await con.ExecuteAsync($@"ALTER TABLE auxpow_candidates DROP CONSTRAINT IF EXISTS {mutation.Name};
                    ALTER TABLE auxpow_candidates ADD CONSTRAINT {mutation.Name} {mutation.Exact};");
            }
        }
    }

    [Fact]
    public async Task Readiness_RejectsEveryWeakenedPayoutOutboxConstraint()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();

        // Normalize the formerly unnamed transaction-state constraint so every mutation can be restored exactly.
        await con.ExecuteAsync(@"DO $normalize$
            DECLARE candidate RECORD;
            BEGIN
                FOR candidate IN
                    SELECT conname
                    FROM pg_constraint
                    WHERE conrelid = 'public.payout_outbox'::regclass
                        AND contype = 'c'
                        AND pg_get_constraintdef(oid) LIKE '%broadcast%completed%transactionid%'
                        AND conname <> 'payout_outbox_transactionid_check'
                LOOP
                    EXECUTE format('ALTER TABLE payout_outbox DROP CONSTRAINT %I', candidate.conname);
                END LOOP;
                ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_transaction_state_check;
                ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_transaction_state_check
                    CHECK((status IN ('broadcast', 'completed')) = (transactionid IS NOT NULL));
            END
            $normalize$;");

        var mutations = new[]
        {
            new ConstraintMutation("payout_outbox_status_check",
                "CHECK(status <> 'invalid')",
                "CHECK(status IN ('prepared', 'broadcasting', 'broadcast', 'completed', 'unknown', 'failed', 'identity_mismatch', 'abandoned'))"),
            new ConstraintMutation("payout_outbox_networkid_check",
                "CHECK(networkid ~ '^[0-9a-f]{64}$' OR TRUE)",
                "CHECK(networkid ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_daemonid_check",
                "CHECK(daemonid ~ '^[0-9a-f]{64}$' OR TRUE)",
                "CHECK(daemonid ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_walletid_check",
                "CHECK(walletid ~ '^[0-9a-f]{64}$' OR TRUE)",
                "CHECK(walletid ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_paymentgeneration_check",
                "CHECK(paymentgeneration ~ '^[0-9a-f]{64}$' OR TRUE)",
                "CHECK(paymentgeneration ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_claimowner_check",
                "CHECK(TRUE)",
                "CHECK(claimowner IS NULL OR claimowner ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_claimfencing_check",
                "CHECK(TRUE)",
                "CHECK(claimfencing >= 0)"),
            new ConstraintMutation("payout_outbox_claim_pair_check",
                "CHECK(TRUE)",
                "CHECK((claimowner IS NULL) = (claimexpires IS NULL))"),
            new ConstraintMutation("payout_outbox_broadcasting_claim_check",
                "CHECK(TRUE)",
                "CHECK(status <> 'broadcasting' OR (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND claimfencing > 0))"),
            new ConstraintMutation("payout_outbox_reservations_check",
                "CHECK(TRUE)",
                "CHECK(jsonb_typeof(reservations) = 'array' AND jsonb_array_length(reservations) > 0)"),
            new ConstraintMutation("payout_outbox_transactionid_check",
                "CHECK(transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$' OR TRUE)",
                "CHECK(transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_transaction_state_check",
                "CHECK(status <> 'broadcast' OR transactionid IS NOT NULL)",
                "CHECK((status IN ('broadcast', 'completed')) = (transactionid IS NOT NULL))"),
        };

        var repo = new AuxPowCandidateRepository();
        foreach(var mutation in mutations)
        {
            try
            {
                await con.ExecuteAsync($@"ALTER TABLE payout_outbox DROP CONSTRAINT {mutation.Name};
                    ALTER TABLE payout_outbox ADD CONSTRAINT {mutation.Name} {mutation.Weakened};");
                Assert.False(await repo.IsReadyAsync(con, CancellationToken.None),
                    $"Readiness accepted weakened constraint {mutation.Name}");
            }
            finally
            {
                await con.ExecuteAsync($@"ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS {mutation.Name};
                    ALTER TABLE payout_outbox ADD CONSTRAINT {mutation.Name} {mutation.Exact};");
            }
        }
    }

    [Fact]
    public async Task Readiness_RejectsEveryWeakenedReconciliationAuditConstraint()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        var mutations = new[]
        {
            new ConstraintMutation("payout_outbox_reconciliation_action_check",
                "CHECK(TRUE)",
                "CHECK(action IN ('attach-verified-broadcast', 'abandon-ambiguous-broadcast'))"),
            new ConstraintMutation("payout_outbox_reconciliation_previousstatus_check",
                "CHECK(TRUE)", "CHECK(previousstatus IN ('broadcasting', 'unknown', 'failed'))"),
            new ConstraintMutation("payout_outbox_reconciliation_transactionid_check",
                "CHECK(TRUE)", "CHECK(transactionid ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_reconciliation_proof_check",
                "CHECK(TRUE)", "CHECK(char_length(btrim(proof)) > 0)"),
            new ConstraintMutation("payout_outbox_reconciliation_requestsha256_check",
                "CHECK(TRUE)", "CHECK(requestsha256 ~ '^[0-9a-f]{64}$')"),
            new ConstraintMutation("payout_outbox_reconciliation_actor_check",
                "CHECK(TRUE)", "CHECK(char_length(btrim(actor)) > 0)"),
            new ConstraintMutation("payout_outbox_reconciliation_action_transaction_check",
                "CHECK(transactionid IS NOT NULL)",
                "CHECK((action = 'attach-verified-broadcast') = (transactionid IS NOT NULL))"),
            new ConstraintMutation("payout_outbox_reconciliation_risk_check",
                "CHECK(TRUE)",
                "CHECK(riskaccepted = (action = 'abandon-ambiguous-broadcast'))"),
        };

        var repo = new AuxPowCandidateRepository();
        foreach(var mutation in mutations)
        {
            try
            {
                await con.ExecuteAsync($@"ALTER TABLE payout_outbox_reconciliation_audit
                    DROP CONSTRAINT {mutation.Name};
                    ALTER TABLE payout_outbox_reconciliation_audit
                    ADD CONSTRAINT {mutation.Name} {mutation.Weakened};");
                Assert.False(await repo.IsReadyAsync(con, CancellationToken.None),
                    $"Readiness accepted weakened constraint {mutation.Name}");
            }
            finally
            {
                await con.ExecuteAsync($@"ALTER TABLE payout_outbox_reconciliation_audit
                    DROP CONSTRAINT IF EXISTS {mutation.Name};
                    ALTER TABLE payout_outbox_reconciliation_audit
                    ADD CONSTRAINT {mutation.Name} {mutation.Exact};");
            }
        }
    }

    [Fact]
    public async Task ClaimPrepared_RejectsNonPositiveLease()
    {
        var repo = new AuxPowCandidateRepository();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ClaimPreparedAsync(null,
            "block", "owner", TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task ClaimRecoverable_RejectsInvalidDurations()
    {
        var repo = new AuxPowCandidateRepository();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ClaimRecoverableAsync(null,
            "pool", new string('b', 64), new string('c', 64), "nmc", 1, new string('a', 64),
            new string('d', 64), "owner", TimeSpan.FromTicks(-1),
            TimeSpan.FromMinutes(5), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => repo.ClaimRecoverableAsync(null,
            "pool", new string('b', 64), new string('c', 64), "nmc", 1, new string('a', 64),
            new string('d', 64), "owner", TimeSpan.Zero,
            TimeSpan.Zero, CancellationToken.None));
    }

    [Fact]
    public async Task PrepareAndRecovery_UseOnlyDatabaseTime()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE auxpow_candidates
        (
            id BIGSERIAL NOT NULL PRIMARY KEY,
            operationkey TEXT NOT NULL UNIQUE,
            poolid TEXT NOT NULL,
            parentnetworkid TEXT NOT NULL,
            parentdaemonid TEXT NOT NULL,
            auxiliarychain TEXT NOT NULL,
            auxiliarychainid INTEGER NOT NULL,
            auxiliarynetworkid TEXT NOT NULL,
            auxiliarydaemonid TEXT NOT NULL,
            blockhash TEXT NOT NULL,
            parentblockhash TEXT NOT NULL,
            auxpowpayload TEXT NOT NULL,
            auxpowpayloadhash TEXT NOT NULL,
            coinbasevalue BIGINT NOT NULL,
            rewardsnapshot JSONB NOT NULL,
            rewardsnapshotkey TEXT NOT NULL,
            status TEXT NOT NULL,
            claimowner TEXT NULL,
            claimexpires TIMESTAMPTZ NULL,
            claimgeneration BIGINT NOT NULL DEFAULT 0,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL
        )");

        var repo = new AuxPowCandidateRepository();
        var future = Candidate("future", DateTime.UtcNow.AddDays(1));
        var past = Candidate("past", DateTime.UtcNow.AddDays(-1));

        Assert.Equal(AuxPowCandidatePrepareResult.Inserted,
            await repo.PrepareAsync(con, future, CancellationToken.None));
        Assert.Equal(AuxPowCandidatePrepareResult.Inserted,
            await repo.PrepareAsync(con, past, CancellationToken.None));

        var persistedTimes = await con.QuerySingleAsync<(DateTime Created, DateTime Updated, DateTime DbNow)>(
            @"SELECT created, updated, now() AS dbnow
              FROM auxpow_candidates
              WHERE blockhash = @blockHash", new { future.BlockHash });
        Assert.InRange(Math.Abs((persistedTimes.DbNow - persistedTimes.Created).TotalSeconds), 0, 5);
        Assert.InRange(Math.Abs((persistedTimes.DbNow - persistedTimes.Updated).TotalSeconds), 0, 5);

        var premature = await repo.ClaimRecoverableAsync(con, future.PoolId, future.ParentNetworkId,
            future.ParentDaemonId, future.AuxiliaryChain,
            future.AuxiliaryChainId, future.AuxiliaryNetworkId, future.AuxiliaryDaemonId, "premature",
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Empty(premature);

        var wrongParent = await repo.ClaimRecoverableAsync(con, future.PoolId, new string('e', 64),
            future.ParentDaemonId, future.AuxiliaryChain, future.AuxiliaryChainId,
            future.AuxiliaryNetworkId, future.AuxiliaryDaemonId, "wrong-parent", TimeSpan.Zero,
            TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Empty(wrongParent);

        var recovered = await repo.ClaimRecoverableAsync(con, future.PoolId, future.ParentNetworkId,
            future.ParentDaemonId, future.AuxiliaryChain,
            future.AuxiliaryChainId, future.AuxiliaryNetworkId, future.AuxiliaryDaemonId, "recovery",
            TimeSpan.Zero, TimeSpan.FromMinutes(5), CancellationToken.None);
        var candidate = Assert.Single(recovered);
        Assert.Equal(future.BlockHash, candidate.BlockHash);
        Assert.Equal(future.ParentNetworkId, candidate.ParentNetworkId);
        Assert.Equal(future.ParentDaemonId, candidate.ParentDaemonId);
        Assert.True(await repo.RenewClaimAsync(con, candidate.OperationKey, "recovery",
            candidate.ClaimGeneration, TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.False(await repo.RenewClaimAsync(con, candidate.OperationKey, "recovery",
            candidate.ClaimGeneration - 1, TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    [Fact]
    public async Task Prepare_BlocksActiveReplacementUntilRejectedAndAllowsSameHashInAnotherPool()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE auxpow_candidates
        (
            id BIGSERIAL NOT NULL PRIMARY KEY,
            operationkey TEXT NOT NULL UNIQUE,
            poolid TEXT NOT NULL,
            parentnetworkid TEXT NOT NULL,
            parentdaemonid TEXT NOT NULL,
            auxiliarychain TEXT NOT NULL,
            auxiliarychainid INTEGER NOT NULL,
            auxiliarynetworkid TEXT NOT NULL,
            auxiliarydaemonid TEXT NOT NULL,
            blockhash TEXT NOT NULL,
            parentblockhash TEXT NOT NULL,
            auxpowpayload TEXT NOT NULL,
            auxpowpayloadhash TEXT NOT NULL,
            coinbasevalue BIGINT NOT NULL,
            rewardsnapshot JSONB NOT NULL,
            rewardsnapshotkey TEXT NOT NULL,
            status TEXT NOT NULL,
            claimowner TEXT NULL,
            claimexpires TIMESTAMPTZ NULL,
            claimgeneration BIGINT NOT NULL DEFAULT 0,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL
        )");

        await con.ExecuteAsync(@"CREATE UNIQUE INDEX uq_auxpow_candidates_pool_active_block
            ON auxpow_candidates(poolid, blockhash)
            WHERE status IN ('prepared', 'unknown', 'accepted')");

        var repo = new AuxPowCandidateRepository();
        var original = Candidate("shared", DateTime.UtcNow);
        var replacement = Candidate("replacement", DateTime.UtcNow, original.BlockHash, original.PoolId);
        var otherPool = Candidate("other-pool", DateTime.UtcNow, original.BlockHash, "other-pool");

        Assert.Equal(AuxPowCandidatePrepareResult.Inserted,
            await repo.PrepareAsync(con, original, CancellationToken.None));
        Assert.Equal(AuxPowCandidatePrepareResult.ExistingPrepared,
            await repo.PrepareAsync(con, original, CancellationToken.None));
        Assert.Equal(AuxPowCandidatePrepareResult.Conflict,
            await repo.PrepareAsync(con, replacement, CancellationToken.None));
        Assert.Equal(AuxPowCandidatePrepareResult.Inserted,
            await repo.PrepareAsync(con, otherPool, CancellationToken.None));
        Assert.True(await repo.SetStatusAsync(con, original.OperationKey, AuxPowCandidateStatus.Rejected,
            CancellationToken.None));
        Assert.Equal(AuxPowCandidatePrepareResult.Inserted,
            await repo.PrepareAsync(con, replacement, CancellationToken.None));
        Assert.Equal(3, await con.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM auxpow_candidates WHERE blockhash = @blockHash",
            new { original.BlockHash }));
    }

    [Fact]
    public async Task Prepare_ConcurrentReplacementProofs_OnlyOneBecomesActive()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var firstCon = new NpgsqlConnection(connectionString);
        await using var secondCon = new NpgsqlConnection(connectionString);
        await firstCon.OpenAsync();
        await secondCon.OpenAsync();

        var repo = new AuxPowCandidateRepository();
        var blockHash = $"parallel-{Guid.NewGuid():N}";
        var poolId = $"pool-{Guid.NewGuid():N}";
        var first = Candidate("parallel-first", DateTime.UtcNow, blockHash, poolId);
        var second = Candidate("parallel-second", DateTime.UtcNow, blockHash, poolId);

        try
        {
            var results = await Task.WhenAll(
                repo.PrepareAsync(firstCon, first, CancellationToken.None),
                repo.PrepareAsync(secondCon, second, CancellationToken.None));

            Assert.Equal(1, results.Count(x => x == AuxPowCandidatePrepareResult.Inserted));
            Assert.Equal(1, results.Count(x => x == AuxPowCandidatePrepareResult.Conflict));
            Assert.Equal(1, await firstCon.ExecuteScalarAsync<int>(@"SELECT count(*)
                FROM auxpow_candidates
                WHERE poolid = @poolId AND blockhash = @blockHash
                    AND status IN ('prepared', 'unknown', 'accepted')", new { poolId, blockHash }));
        }
        finally
        {
            await firstCon.ExecuteAsync(
                "DELETE FROM auxpow_candidates WHERE poolid = @poolId AND blockhash = @blockHash",
                new { poolId, blockHash });
        }
    }

    private sealed record ConstraintMutation(string Name, string Weakened, string Exact);

    private static AuxPowCandidate Candidate(string discriminator, DateTime created,
        string blockHash = null, string poolId = "clock-skew-pool")
    {
        return new AuxPowCandidate
        {
            PoolId = poolId,
            ParentNetworkId = new string('b', 64),
            ParentDaemonId = new string('c', 64),
            AuxiliaryChain = "nmc",
            AuxiliaryChainId = 1,
            AuxiliaryNetworkId = new string('a', 64),
            AuxiliaryDaemonId = "nmc|127.0.0.1|8336",
            BlockHash = blockHash ?? $"block-{discriminator}",
            ParentBlockHash = $"parent-{discriminator}",
            AuxPowPayload = $"auxpow-{discriminator}",
            AuxPowPayloadHash = $"payload-hash-{discriminator}",
            CoinbaseValue = 123,
            RewardSnapshot = new RewardSnapshot(MergeMiningPayoutMode.Fb, "fb-address", "mflex-treasury"),
            Created = created,
        };
    }
}
