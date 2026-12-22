using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;
using Newtonsoft.Json;
using Xunit;
using Xunit.Sdk;

namespace Miningcore.Tests.Persistence.Postgres;

public class PayoutOutboxRepositoryTests
{
    private static readonly PayoutOutboxReconciliationAudit Audit = new("test", "proof", new string('a', 64),
        "test-actor");
    private static readonly PayoutSideEffectIdentity Identity =
        new(new string('1', 64), new string('2', 64), new string('3', 64));
    private static readonly string PaymentGeneration = new('e', 64);
    private static readonly string ClaimOwner = new('c', 64);
    private static readonly string TxId = new('a', 64);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task Prepare_PersistsCanonicalBalanceSnapshotWithoutPostgresNul()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE payout_outbox
        (
            batchkey TEXT NOT NULL PRIMARY KEY,
            sourcekey TEXT NOT NULL,
            poolid TEXT NOT NULL,
            coin TEXT NOT NULL,
            outputs JSONB NOT NULL,
            reservations JSONB NULL,
            paymentgeneration TEXT NULL,
            claimowner TEXT NULL,
            claimfencing BIGINT NOT NULL DEFAULT 0,
            claimexpires TIMESTAMPTZ NULL,
            networkid TEXT NULL,
            daemonid TEXT NULL,
            walletid TEXT NULL,
            status TEXT NOT NULL,
            transactionid TEXT NULL,
            candidatetransactionid TEXT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL
        );
        CREATE TEMP TABLE balances
        (
            poolid TEXT NOT NULL,
            address TEXT NOT NULL,
            amount NUMERIC NOT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL,
            PRIMARY KEY(poolid, address)
        )");

        var balanceUpdated = await con.ExecuteScalarAsync<DateTime>(@"INSERT INTO balances
            (poolid, address, amount, created, updated)
            VALUES ('pool', 'address', 1.25, now(), now())
            RETURNING updated");
        var intent = PayoutOutboxIntent.Create("pool", "MFLEX",
            $"address\01.25\0{balanceUpdated.ToUniversalTime().Ticks}",
            [new PayoutOutboxOutput("address", 1.25m)], Identity,
            [new PayoutBalanceReservation("address", 1.25m, balanceUpdated)],
            PaymentGeneration, DateTime.UtcNow);
        var repo = new PayoutOutboxRepository();

        Assert.Equal(PayoutOutboxPrepareResult.Inserted, await repo.PrepareAsync(con, intent,
            [new PayoutBalanceReservation("address", 1.25m, balanceUpdated)], CancellationToken.None));
        var storedSourceKey = await con.ExecuteScalarAsync<string>(
            "SELECT sourcekey FROM payout_outbox WHERE batchkey = @batchKey", new { intent.BatchKey });
        Assert.DoesNotContain('\0', storedSourceKey);
        Assert.Matches("^[0-9a-f]{64}$", storedSourceKey);
    }

    [Fact]
    public async Task Prepare_MissingReservationPersistsExactBatchBeforeDurableFailureClassification()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE payout_outbox
        (
            batchkey TEXT NOT NULL PRIMARY KEY,
            sourcekey TEXT NOT NULL,
            poolid TEXT NOT NULL,
            coin TEXT NOT NULL,
            outputs JSONB NOT NULL,
            reservations JSONB NULL,
            paymentgeneration TEXT NULL,
            claimowner TEXT NULL,
            claimfencing BIGINT NOT NULL DEFAULT 0,
            claimexpires TIMESTAMPTZ NULL,
            networkid TEXT NULL,
            daemonid TEXT NULL,
            walletid TEXT NULL,
            status TEXT NOT NULL,
            transactionid TEXT NULL,
            candidatetransactionid TEXT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL
        );
        CREATE UNIQUE INDEX payout_outbox_pool_open ON payout_outbox(poolid)
            WHERE status IN ('prepared', 'broadcasting', 'broadcast', 'unknown', 'failed');
        CREATE TEMP TABLE balances
        (
            poolid TEXT NOT NULL,
            address TEXT NOT NULL,
            amount NUMERIC NOT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL,
            PRIMARY KEY(poolid, address)
        )");
        var reservations = new[]
        {
            new PayoutBalanceReservation("missing", 1.25m, DateTime.UtcNow),
        };
        var intent = PayoutOutboxIntent.Create("pool", "MFLEX", "missing-source",
            [new PayoutOutboxOutput("missing", 1.25m)], Identity, reservations,
            PaymentGeneration, DateTime.UtcNow);
        var repo = new PayoutOutboxRepository();

        Assert.Equal(PayoutOutboxPrepareResult.Inserted,
            await repo.PrepareAsync(con, intent, reservations, CancellationToken.None));
        Assert.Equal("prepared", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = @batchKey", new { intent.BatchKey }));

        Assert.Null(await repo.TryClaimBroadcastAsync(con, intent.BatchKey, Identity, reservations,
            PaymentGeneration, ClaimOwner, ClaimLease, CancellationToken.None));
        Assert.Equal("failed", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = @batchKey", new { intent.BatchKey }));
    }

    [Fact]
    public async Task Prepare_CompetingPoolBatchReturnsConflictInsteadOfUniqueViolation()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE payout_outbox
        (
            batchkey TEXT NOT NULL PRIMARY KEY,
            sourcekey TEXT NOT NULL,
            poolid TEXT NOT NULL,
            coin TEXT NOT NULL,
            outputs JSONB NOT NULL,
            reservations JSONB NULL,
            paymentgeneration TEXT NULL,
            claimowner TEXT NULL,
            claimfencing BIGINT NOT NULL DEFAULT 0,
            claimexpires TIMESTAMPTZ NULL,
            networkid TEXT NULL,
            daemonid TEXT NULL,
            walletid TEXT NULL,
            status TEXT NOT NULL,
            transactionid TEXT NULL,
            candidatetransactionid TEXT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL
        );
        CREATE UNIQUE INDEX payout_outbox_pool_open ON payout_outbox(poolid)
            WHERE status IN ('prepared', 'broadcasting', 'broadcast', 'unknown', 'failed');
        CREATE TEMP TABLE balances
        (
            poolid TEXT NOT NULL,
            address TEXT NOT NULL,
            amount NUMERIC NOT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL,
            PRIMARY KEY(poolid, address)
        )");
        await con.ExecuteAsync(@"INSERT INTO payout_outbox
            (batchkey, sourcekey, poolid, coin, outputs, status, created, updated)
            VALUES ('existing', 'existing-source', 'pool', 'MFLEX', '[]', 'prepared', now(), now())");
        var reservations = new[] { new PayoutBalanceReservation("address", 1m, DateTime.UtcNow) };
        var intent = PayoutOutboxIntent.Create("pool", "MFLEX", "competing-source",
            [new PayoutOutboxOutput("address", 1m)], Identity, reservations,
            PaymentGeneration, DateTime.UtcNow);
        var repo = new PayoutOutboxRepository();

        Assert.Equal(PayoutOutboxPrepareResult.Conflict,
            await repo.PrepareAsync(con, intent, reservations, CancellationToken.None));
        Assert.Equal(1, await con.ExecuteScalarAsync<int>("SELECT count(*) FROM payout_outbox"));
        Assert.Equal("prepared", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'existing'"));
    }

    [Fact]
    public async Task AttachVerifiedBroadcast_UpdatesAndAuditsInOneCasTransaction()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            throw new SkipException("Set MININGCORE_TEST_POSTGRES to run PostgreSQL integration tests");

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE payout_outbox
        (
            batchkey TEXT NOT NULL PRIMARY KEY,
            status TEXT NOT NULL,
            transactionid TEXT NULL,
            candidatetransactionid TEXT NULL,
            claimowner TEXT NULL,
            claimexpires TIMESTAMPTZ NULL,
            updated TIMESTAMPTZ NOT NULL
        );
        CREATE TEMP TABLE payout_outbox_reconciliation_audit
        (
            batchkey TEXT NOT NULL,
            action TEXT NOT NULL,
            previousstatus TEXT NOT NULL,
            previousupdated TIMESTAMPTZ NOT NULL,
            transactionid TEXT NULL,
            proof TEXT NOT NULL,
            requestsha256 TEXT NOT NULL,
            actor TEXT NOT NULL,
            riskaccepted BOOLEAN NOT NULL
        )");
        var batchKey = new string('b', 64);
        var requestHash = new string('d', 64);
        var updated = await con.ExecuteScalarAsync<DateTime>(@"INSERT INTO payout_outbox
            (batchkey, status, claimowner, claimexpires, updated)
            VALUES (@batchKey, 'unknown', @claimOwner, now() + interval '1 minute', now())
            RETURNING updated", new { batchKey, claimOwner = ClaimOwner });
        var repo = new PayoutOutboxRepository();

        await repo.AttachVerifiedBroadcastAsync(con, batchKey, PayoutOutboxStatus.Unknown,
            updated, TxId, "wallet-rpc-v1:proof", requestHash, "operator@host", CancellationToken.None);

        Assert.Equal("broadcast", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = @batchKey", new { batchKey }));
        Assert.Equal(TxId, await con.ExecuteScalarAsync<string>(
            "SELECT transactionid FROM payout_outbox WHERE batchkey = @batchKey", new { batchKey }));
        Assert.Null(await con.ExecuteScalarAsync<string>(
            "SELECT claimowner FROM payout_outbox WHERE batchkey = @batchKey", new { batchKey }));
        Assert.Equal(1, await con.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM payout_outbox_reconciliation_audit WHERE batchkey = @batchKey", new { batchKey }));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.AttachVerifiedBroadcastAsync(con, batchKey, PayoutOutboxStatus.Unknown,
                updated, TxId, "wallet-rpc-v1:proof", requestHash, "operator@host", CancellationToken.None));
        Assert.Equal(1, await con.ExecuteScalarAsync<int>(
            "SELECT count(*) FROM payout_outbox_reconciliation_audit WHERE batchkey = @batchKey", new { batchKey }));
    }

    [Fact]
    public async Task MarkBroadcasting_RevalidatesPreparedReservationsAtomically()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            return;

        await using var con = new NpgsqlConnection(connectionString);
        await con.OpenAsync();
        await con.ExecuteAsync(@"CREATE TEMP TABLE payout_outbox
        (
            batchkey TEXT NOT NULL PRIMARY KEY,
            sourcekey TEXT NOT NULL,
            poolid TEXT NOT NULL,
            coin TEXT NOT NULL,
            outputs JSONB NOT NULL,
            reservations JSONB NULL,
            paymentgeneration TEXT NULL,
            claimowner TEXT NULL,
            claimfencing BIGINT NOT NULL DEFAULT 0,
            claimexpires TIMESTAMPTZ NULL,
            networkid TEXT NULL,
            daemonid TEXT NULL,
            walletid TEXT NULL,
            status TEXT NOT NULL,
            transactionid TEXT NULL,
            candidatetransactionid TEXT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL
        );
        CREATE TEMP TABLE balances
        (
            poolid TEXT NOT NULL,
            address TEXT NOT NULL,
            amount NUMERIC NOT NULL,
            created TIMESTAMPTZ NOT NULL,
            updated TIMESTAMPTZ NOT NULL,
            PRIMARY KEY(poolid, address)
        )");

        var balanceUpdated = await con.ExecuteScalarAsync<DateTime>(@"INSERT INTO balances
            (poolid, address, amount, created, updated)
            VALUES ('pool', 'address', 1.5, now(), now())
            RETURNING updated");
        var storedReservations = new[] { new PayoutBalanceReservation("address", 1.25m, balanceUpdated) };
        await con.ExecuteAsync(@"INSERT INTO payout_outbox
            (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                networkid, daemonid, walletid, status, created, updated)
            VALUES ('batch', 'source', 'pool', 'FB', '[{""Address"":""address"",""Amount"":1.25}]',
                CAST(@reservations AS jsonb), @paymentGeneration,
                repeat('1', 64), repeat('2', 64), repeat('3', 64), 'prepared', now(), now())",
            new { reservations = JsonConvert.SerializeObject(storedReservations), paymentGeneration = PaymentGeneration });
        var repo = new PayoutOutboxRepository();
        var wrongIdentity = new PayoutSideEffectIdentity(new string('9', 64), Identity.DaemonId,
            Identity.WalletId);

        Assert.Null(await repo.TryClaimBroadcastAsync(con, "batch", wrongIdentity,
            [new PayoutBalanceReservation("address", 1.25m, balanceUpdated)], PaymentGeneration, ClaimOwner,
            ClaimLease, CancellationToken.None));
        Assert.Equal("failed", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));
        await con.ExecuteAsync("UPDATE payout_outbox SET status = 'prepared' WHERE batchkey = 'batch'");

        Assert.Null(await repo.TryClaimBroadcastAsync(con, "batch", Identity,
            [new PayoutBalanceReservation("address", 1.25m, balanceUpdated.AddTicks(-1))],
            PaymentGeneration, ClaimOwner, ClaimLease, CancellationToken.None));
        Assert.Equal("failed", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));

        await con.ExecuteAsync("UPDATE payout_outbox SET status = 'prepared' WHERE batchkey = 'batch'");

        Assert.Null(await repo.TryClaimBroadcastAsync(con, "batch", Identity,
            [new PayoutBalanceReservation("address", 1.0m, balanceUpdated)], PaymentGeneration, ClaimOwner,
            ClaimLease, CancellationToken.None));
        Assert.Equal("failed", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));

        await con.ExecuteAsync("UPDATE payout_outbox SET status = 'prepared' WHERE batchkey = 'batch'");

        balanceUpdated = await con.ExecuteScalarAsync<DateTime>(@"UPDATE balances
            SET amount = 1.0, updated = now() + interval '1 second'
            WHERE poolid = 'pool' AND address = 'address'
            RETURNING updated");
        Assert.Null(await repo.TryClaimBroadcastAsync(con, "batch", Identity,
            [new PayoutBalanceReservation("address", 1.25m, balanceUpdated)], PaymentGeneration, ClaimOwner,
            ClaimLease, CancellationToken.None));
        Assert.Equal("failed", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));

        await con.ExecuteAsync("UPDATE payout_outbox SET status = 'prepared' WHERE batchkey = 'batch'");

        balanceUpdated = await con.ExecuteScalarAsync<DateTime>(@"UPDATE balances
            SET amount = 1.5, updated = now() + interval '2 seconds'
            WHERE poolid = 'pool' AND address = 'address'
            RETURNING updated");
        storedReservations = [new PayoutBalanceReservation("address", 1.25m, balanceUpdated)];
        await con.ExecuteAsync(@"UPDATE payout_outbox
            SET reservations = CAST(@reservations AS jsonb)
            WHERE batchkey = 'batch'", new { reservations = JsonConvert.SerializeObject(storedReservations) });
        var claim = await repo.TryClaimBroadcastAsync(con, "batch", Identity,
            storedReservations, PaymentGeneration, ClaimOwner,
            ClaimLease, CancellationToken.None);
        Assert.NotNull(claim);
        Assert.Equal(ClaimOwner, claim.Owner);
        Assert.Equal(1, claim.Fencing);
        Assert.Equal("prepared", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));

        Assert.Null(await repo.TryClaimBroadcastAsync(con, "batch", Identity,
            storedReservations, PaymentGeneration, new string('d', 64),
            ClaimLease, CancellationToken.None));

        var staleClaim = claim with { Fencing = claim.Fencing + 1 };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.BeginBroadcastAsync(con, "batch", staleClaim, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.ReleaseBroadcastClaimAsync(con, "batch", staleClaim, CancellationToken.None));

        await con.ExecuteAsync(
            "UPDATE payout_outbox SET claimexpires = now() - interval '1 second' WHERE batchkey = 'batch'");
        var replacementOwner = new string('d', 64);
        var replacementClaim = await repo.TryClaimBroadcastAsync(con, "batch", Identity,
            storedReservations, PaymentGeneration, replacementOwner,
            ClaimLease, CancellationToken.None);
        Assert.NotNull(replacementClaim);
        Assert.Equal(replacementOwner, replacementClaim.Owner);
        Assert.Equal(2, replacementClaim.Fencing);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.BeginBroadcastAsync(con, "batch", claim, CancellationToken.None));

        await repo.BeginBroadcastAsync(con, "batch", replacementClaim, CancellationToken.None);
        Assert.Equal("broadcasting", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.ReleaseBroadcastClaimAsync(con, "batch", replacementClaim, CancellationToken.None));

        await repo.CheckpointBroadcastCandidateAsync(con, "batch", TxId, replacementClaim,
            CancellationToken.None);
        Assert.Equal(TxId, await con.ExecuteScalarAsync<string>(
            "SELECT candidatetransactionid FROM payout_outbox WHERE batchkey = 'batch'"));
        await con.ExecuteAsync(
            "UPDATE payout_outbox SET claimexpires = now() - interval '1 second' WHERE batchkey = 'batch'");
        await repo.MarkBroadcastAsync(con, "batch", TxId, replacementClaim, CancellationToken.None);
        Assert.Equal("broadcast", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = 'batch'"));
        Assert.Null(await con.ExecuteScalarAsync<string>(
            "SELECT candidatetransactionid FROM payout_outbox WHERE batchkey = 'batch'"));
    }
}