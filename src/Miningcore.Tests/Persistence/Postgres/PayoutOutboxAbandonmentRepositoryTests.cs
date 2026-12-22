using System;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Postgres.Repositories;
using Npgsql;
using Xunit;

namespace Miningcore.Tests.Persistence.Postgres;

public class PayoutOutboxAbandonmentRepositoryTests
{
    private static readonly string BatchKey = new('b', 64);
    private static readonly string FailedBatchKey = new('e', 64);
    private static readonly string UnknownBatchKey = new('f', 64);
    private static readonly string ClaimOwner = new('c', 64);
    private static readonly string Candidate = new('a', 64);
    private static readonly string RequestHash = new('d', 64);

    [Fact]
    public async Task AbandonAmbiguousBroadcast_RequiresExpiredCandidateFreeCasAndAuditsRisk()
    {
        var connectionString = Environment.GetEnvironmentVariable("MININGCORE_TEST_POSTGRES");
        if(string.IsNullOrWhiteSpace(connectionString))
            return;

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
        var updated = await con.ExecuteScalarAsync<DateTime>(@"INSERT INTO payout_outbox
            (batchkey, status, claimowner, claimexpires, updated)
            VALUES (@BatchKey, 'broadcasting', @ClaimOwner, now() + interval '1 minute', now())
            RETURNING updated", new { BatchKey, ClaimOwner });
        var repo = new PayoutOutboxRepository();

        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.AbandonAmbiguousBroadcastAsync(
            con, BatchKey, PayoutOutboxStatus.Broadcasting, updated, "risk-proof", RequestHash,
            "operator@host", CancellationToken.None));

        await con.ExecuteAsync(@"UPDATE payout_outbox
            SET claimexpires = now() - interval '1 second', candidatetransactionid = @Candidate
            WHERE batchkey = @BatchKey", new { BatchKey, Candidate });
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.AbandonAmbiguousBroadcastAsync(
            con, BatchKey, PayoutOutboxStatus.Broadcasting, updated, "risk-proof", RequestHash,
            "operator@host", CancellationToken.None));

        await con.ExecuteAsync("UPDATE payout_outbox SET candidatetransactionid = NULL WHERE batchkey = @BatchKey",
            new { BatchKey });
        await repo.AbandonAmbiguousBroadcastAsync(con, BatchKey, PayoutOutboxStatus.Broadcasting,
            updated, "risk-proof", RequestHash, "operator@host", CancellationToken.None);

        Assert.Equal("abandoned", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = @BatchKey", new { BatchKey }));
        Assert.True(await con.ExecuteScalarAsync<bool>(@"SELECT riskaccepted
            FROM payout_outbox_reconciliation_audit WHERE batchkey = @BatchKey", new { BatchKey }));
        Assert.Equal("abandon-ambiguous-broadcast", await con.ExecuteScalarAsync<string>(@"SELECT action
            FROM payout_outbox_reconciliation_audit WHERE batchkey = @BatchKey", new { BatchKey }));

        var failedUpdated = await con.ExecuteScalarAsync<DateTime>(@"INSERT INTO payout_outbox
            (batchkey, status, updated) VALUES (@FailedBatchKey, 'failed', now()) RETURNING updated",
            new { FailedBatchKey });
        await repo.AbandonAmbiguousBroadcastAsync(con, FailedBatchKey, PayoutOutboxStatus.Failed,
            failedUpdated, "risk-proof", RequestHash, "operator@host", CancellationToken.None);
        Assert.Equal("abandoned", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = @FailedBatchKey", new { FailedBatchKey }));
        Assert.Equal("failed", await con.ExecuteScalarAsync<string>(@"SELECT previousstatus
            FROM payout_outbox_reconciliation_audit WHERE batchkey = @FailedBatchKey", new { FailedBatchKey }));

        var unknownUpdated = await con.ExecuteScalarAsync<DateTime>(@"INSERT INTO payout_outbox
            (batchkey, status, claimowner, claimexpires, updated)
            VALUES (@UnknownBatchKey, 'unknown', @ClaimOwner, now() - interval '1 second', now())
            RETURNING updated", new { UnknownBatchKey, ClaimOwner });
        await repo.AbandonAmbiguousBroadcastAsync(con, UnknownBatchKey, PayoutOutboxStatus.Unknown,
            unknownUpdated, "risk-proof", RequestHash, "operator@host", CancellationToken.None);
        Assert.Equal("abandoned", await con.ExecuteScalarAsync<string>(
            "SELECT status FROM payout_outbox WHERE batchkey = @UnknownBatchKey", new { UnknownBatchKey }));
        Assert.Equal("unknown", await con.ExecuteScalarAsync<string>(@"SELECT previousstatus
            FROM payout_outbox_reconciliation_audit WHERE batchkey = @UnknownBatchKey", new { UnknownBatchKey }));
    }
}
