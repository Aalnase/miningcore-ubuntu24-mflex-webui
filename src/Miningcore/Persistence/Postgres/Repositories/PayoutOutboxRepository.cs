using System.Data;
using Dapper;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Newtonsoft.Json;

namespace Miningcore.Persistence.Postgres.Repositories;

public class PayoutOutboxRepository : IPayoutOutboxRepository
{
    private sealed class OutboxRow
    {
        public string BatchKey { get; init; }
        public string SourceKey { get; init; }
        public string PoolId { get; init; }
        public string Coin { get; init; }
        public string Outputs { get; init; }
        public string Reservations { get; init; }
        public string PaymentGeneration { get; init; }
        public string NetworkId { get; init; }
        public string DaemonId { get; init; }
        public string WalletId { get; init; }
        public string Status { get; init; }
        public string TransactionId { get; init; }
        public string CandidateTransactionId { get; init; }
        public DateTime Created { get; init; }
        public DateTime Updated { get; init; }
        public string ClaimOwner { get; init; }
        public long ClaimFencing { get; init; }
        public DateTime? ClaimExpires { get; init; }
    }

    public async Task<PayoutOutboxPrepareResult> PrepareAsync(IDbConnection con, PayoutOutboxIntent intent,
        IReadOnlyList<PayoutBalanceReservation> reservations, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reservations);
        if(intent.Reservations == null || !intent.Reservations.SequenceEqual(reservations))
            throw new InvalidOperationException("Payout intent reservations differ from durable reservation input");

        const string query = @"INSERT INTO payout_outbox
            (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                networkid, daemonid, walletid, status, created, updated)
            VALUES (@batchKey, @sourceKey, @poolId, @coin, CAST(@outputs AS jsonb),
                CAST(@reservations AS jsonb), @paymentGeneration,
                @networkId, @daemonId, @walletId, 'prepared', @created, @created)
            ON CONFLICT DO NOTHING
            RETURNING 'inserted'";
        const string existingQuery = @"SELECT CASE
                WHEN poolid = @poolId AND coin = @coin AND sourcekey = @sourceKey
                    AND outputs = CAST(@outputs AS jsonb) AND networkid = @networkId
                    AND reservations = CAST(@reservations AS jsonb)
                    AND paymentgeneration = @paymentGeneration
                    AND daemonid = @daemonId AND walletid = @walletId
                THEN 'existing_' || status
                ELSE 'conflict'
            END
            FROM payout_outbox
            WHERE batchkey = @batchKey";

        using var tx = con.BeginTransaction();
        try
        {
            var args = new
            {
                intent.BatchKey,
                intent.SourceKey,
                intent.PoolId,
                intent.Coin,
                outputs = JsonConvert.SerializeObject(intent.Outputs),
                reservations = JsonConvert.SerializeObject(intent.Reservations),
                intent.PaymentGeneration,
                intent.SideEffectIdentity.NetworkId,
                intent.SideEffectIdentity.DaemonId,
                intent.SideEffectIdentity.WalletId,
                intent.Created,
            };
            var result = await con.ExecuteScalarAsync<string>(new CommandDefinition(query, args, tx,
                cancellationToken: ct));
            if(result == null)
                result = await con.ExecuteScalarAsync<string>(new CommandDefinition(existingQuery, args, tx,
                    cancellationToken: ct));

            var prepared = result switch
            {
                "inserted" => PayoutOutboxPrepareResult.Inserted,
                "existing_prepared" => PayoutOutboxPrepareResult.ExistingPrepared,
                "existing_broadcasting" => PayoutOutboxPrepareResult.ExistingBroadcasting,
                "existing_broadcast" => PayoutOutboxPrepareResult.ExistingBroadcast,
                "existing_completed" => PayoutOutboxPrepareResult.ExistingCompleted,
                "existing_unknown" => PayoutOutboxPrepareResult.ExistingUnknown,
                "existing_failed" => PayoutOutboxPrepareResult.ExistingFailed,
                "existing_identity_mismatch" => PayoutOutboxPrepareResult.ExistingIdentityMismatch,
                "conflict" or null => PayoutOutboxPrepareResult.Conflict,
                _ => throw new InvalidOperationException($"Unexpected payout outbox prepare result '{result}'"),
            };

            tx.Commit();
            return prepared;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public async Task<PayoutBroadcastClaim> TryClaimBroadcastAsync(IDbConnection con, string batchKey,
        PayoutSideEffectIdentity sideEffectIdentity, IReadOnlyList<PayoutBalanceReservation> reservations,
        string paymentGeneration, string claimOwner, TimeSpan claimLease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reservations);
        var identity = PayoutSideEffectIdentity.Normalize(sideEffectIdentity);
        ValidateHash(paymentGeneration, nameof(paymentGeneration));
        ValidateHash(claimOwner, nameof(claimOwner));
        if(claimLease <= TimeSpan.Zero || claimLease > TimeSpan.FromMinutes(15))
            throw new ArgumentOutOfRangeException(nameof(claimLease));

        using var tx = con.BeginTransaction();
        const string lockBatchQuery = @"SELECT poolid, outputs::text AS outputs,
                reservations::text AS reservations, paymentgeneration,
                networkid, daemonid, walletid
            FROM payout_outbox
            WHERE batchkey = @batchKey AND status = 'prepared' AND transactionid IS NULL
                AND (claimowner IS NULL OR claimexpires <= now())
            FOR UPDATE";
        var batch = await con.QuerySingleOrDefaultAsync<OutboxRow>(new CommandDefinition(lockBatchQuery,
            new { batchKey }, tx, cancellationToken: ct));
        if(batch == null)
        {
            tx.Rollback();
            return null;
        }
        if(CreateIdentity(batch) != identity)
            return await MarkFailedBeforeBroadcastAsync();

        async Task<PayoutBroadcastClaim> MarkFailedBeforeBroadcastAsync()
        {
            const string query = @"UPDATE payout_outbox
                SET status = 'failed', updated = now()
                WHERE batchkey = @batchKey AND status = 'prepared' AND transactionid IS NULL";
            if(await con.ExecuteAsync(new CommandDefinition(query, new { batchKey }, tx,
                cancellationToken: ct)) != 1)
                throw new InvalidOperationException($"Invalid payout outbox pre-broadcast failure transition for {batchKey}");

            tx.Commit();
            return null;
        }

        var outputs = JsonConvert.DeserializeObject<PayoutOutboxOutput[]>(batch.Outputs) ?? [];
        var storedReservations = JsonConvert.DeserializeObject<PayoutBalanceReservation[]>(batch.Reservations) ?? [];
        if(batch.PaymentGeneration != paymentGeneration || !storedReservations.SequenceEqual(reservations))
            return await MarkFailedBeforeBroadcastAsync();
        if(outputs.Length != reservations.Count ||
            outputs.GroupBy(x => x.Address, StringComparer.Ordinal).Any(x => x.Count() != 1))
            return await MarkFailedBeforeBroadcastAsync();

        var reservationsByAddress = reservations
            .GroupBy(x => x.Address, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
        if(reservationsByAddress.Count != reservations.Count || outputs.Any(output =>
            !reservationsByAddress.TryGetValue(output.Address, out var matches) ||
            matches.Length != 1 || matches[0].Amount != output.Amount))
            return await MarkFailedBeforeBroadcastAsync();

        const string lockBalanceQuery = @"SELECT amount FROM balances
            WHERE poolid = @poolId AND address = @address AND amount >= @amount AND updated = @updated
            FOR UPDATE";
        foreach(var reservation in reservations)
        {
            var amount = await con.QuerySingleOrDefaultAsync<decimal?>(new CommandDefinition(lockBalanceQuery,
                new
                {
                    poolId = batch.PoolId,
                    reservation.Address,
                    reservation.Amount,
                    reservation.Updated,
                }, tx, cancellationToken: ct));
            if(amount == null)
                return await MarkFailedBeforeBroadcastAsync();
        }

        const string transitionQuery = @"UPDATE payout_outbox
            SET claimowner = @claimOwner,
                claimfencing = claimfencing + 1,
                claimexpires = now() + make_interval(secs => @claimLeaseSeconds), updated = now()
            WHERE batchkey = @batchKey AND status = 'prepared' AND transactionid IS NULL
                AND (claimowner IS NULL OR claimexpires <= now())
            RETURNING claimowner AS owner, claimfencing AS fencing, claimexpires AS expires";
        var claim = await con.QuerySingleOrDefaultAsync<PayoutBroadcastClaim>(new CommandDefinition(
            transitionQuery, new { batchKey, claimOwner, claimLeaseSeconds = claimLease.TotalSeconds }, tx,
            cancellationToken: ct));
        if(claim == null)
        {
            tx.Rollback();
            return null;
        }

        tx.Commit();
        return claim;
    }

    public async Task BeginBroadcastAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        const string query = @"UPDATE payout_outbox
            SET status = 'broadcasting', updated = now()
            WHERE batchkey = @batchKey AND status = 'prepared' AND transactionid IS NULL
                AND candidatetransactionid IS NULL
                AND claimowner = @owner AND claimfencing = @fencing AND claimexpires > now()";
        if(await con.ExecuteAsync(new CommandDefinition(query,
            new { batchKey, claim.Owner, claim.Fencing }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox broadcast-frontier transition for {batchKey}");
    }

    public async Task CheckpointBroadcastCandidateAsync(IDbConnection con, string batchKey,
        string transactionId, PayoutBroadcastClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ValidateHash(transactionId, nameof(transactionId));
        const string query = @"UPDATE payout_outbox
            SET candidatetransactionid = @transactionId, updated = now()
            WHERE batchkey = @batchKey AND status = 'broadcasting' AND transactionid IS NULL
                AND (candidatetransactionid IS NULL OR candidatetransactionid = @transactionId)
                AND claimowner = @owner AND claimfencing = @fencing";
        if(await con.ExecuteAsync(new CommandDefinition(query,
            new { batchKey, transactionId, claim.Owner, claim.Fencing }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox candidate checkpoint for {batchKey}");
    }

    public async Task MarkIdentityMismatchAsync(IDbConnection con, string batchKey, CancellationToken ct)
    {
        const string query = @"UPDATE payout_outbox
            SET status = 'identity_mismatch', updated = now()
            WHERE batchkey = @batchKey AND status = 'prepared' AND transactionid IS NULL";
        if(await con.ExecuteAsync(new CommandDefinition(query, new { batchKey }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox identity-mismatch transition for {batchKey}");
    }

    public async Task MarkIdentityMismatchAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        const string query = @"UPDATE payout_outbox
            SET status = 'identity_mismatch', updated = now()
            WHERE batchkey = @batchKey AND status = 'prepared' AND transactionid IS NULL
                AND claimowner = @owner AND claimfencing = @fencing AND claimexpires > now()";
        if(await con.ExecuteAsync(new CommandDefinition(query,
            new { batchKey, claim.Owner, claim.Fencing }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException(
                $"Invalid payout outbox claimed identity-mismatch transition for {batchKey}");
    }

    public async Task MarkBroadcastAsync(IDbConnection con, string batchKey, string transactionId,
        PayoutBroadcastClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ValidateHash(transactionId, nameof(transactionId));
        const string query = @"UPDATE payout_outbox
            SET status = 'broadcast', transactionid = @transactionId,
                candidatetransactionid = NULL, updated = now()
            WHERE batchkey = @batchKey AND status = 'broadcasting' AND transactionid IS NULL
                AND candidatetransactionid = @transactionId
                AND claimowner = @owner AND claimfencing = @fencing";
        if(await con.ExecuteAsync(new CommandDefinition(query,
            new { batchKey, transactionId, claim.Owner, claim.Fencing }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox broadcast transition for {batchKey}");
    }

    public async Task ReleaseBroadcastClaimAsync(IDbConnection con, string batchKey,
        PayoutBroadcastClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        const string query = @"UPDATE payout_outbox
            SET claimowner = NULL, claimexpires = NULL, updated = now()
            WHERE batchkey = @batchKey
              AND status = 'prepared'
              AND candidatetransactionid IS NULL
              AND claimowner = @Owner
              AND claimfencing = @Fencing";
        if(await con.ExecuteAsync(new CommandDefinition(query,
            new { batchKey, claim.Owner, claim.Fencing }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox pre-broadcast claim release for {batchKey}");
    }

    public async Task AttachVerifiedBroadcastAsync(IDbConnection con, string batchKey,
        PayoutOutboxStatus expectedStatus, DateTime expectedUpdated, string transactionId,
        string proof, string requestHash, string actor, CancellationToken ct)
    {
        if(expectedStatus is not (PayoutOutboxStatus.Broadcasting or PayoutOutboxStatus.Unknown))
            throw new InvalidOperationException("Only uncertain payout states may attach a verified broadcast");
        if(!IsCanonicalId(batchKey) || !IsCanonicalId(transactionId) || !IsCanonicalId(requestHash))
            throw new InvalidOperationException("Reconciliation identifiers must be canonical lowercase 64-hex values");
        if(string.IsNullOrWhiteSpace(proof) || string.IsNullOrWhiteSpace(actor))
            throw new InvalidOperationException("Authenticated reconciliation proof and actor are required");

        using var tx = con.BeginTransaction(IsolationLevel.Serializable);
        const string update = @"UPDATE payout_outbox
            SET status = 'broadcast', transactionid = @transactionId, candidatetransactionid = NULL,
                claimowner = NULL, claimexpires = NULL, updated = now()
            WHERE batchkey = @batchKey
              AND status = @expectedStatus
              AND updated = @expectedUpdated
              AND transactionid IS NULL
              AND (candidatetransactionid IS NULL OR candidatetransactionid = @transactionId)";
        if(await con.ExecuteAsync(new CommandDefinition(update,
            new { batchKey, expectedStatus = Status(expectedStatus), expectedUpdated, transactionId }, tx,
            cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Payout batch {batchKey} changed before verified broadcast attach");

        const string audit = @"INSERT INTO payout_outbox_reconciliation_audit
            (batchkey, action, previousstatus, previousupdated, transactionid, proof,
                requestsha256, actor, riskaccepted)
            VALUES (@batchKey, 'attach-verified-broadcast', @expectedStatus, @expectedUpdated,
                @transactionId, @proof, @requestHash, @actor, false)";
        if(await con.ExecuteAsync(new CommandDefinition(audit,
            new { batchKey, expectedStatus = Status(expectedStatus), expectedUpdated, transactionId,
                proof, requestHash, actor }, tx, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Failed to audit verified payout broadcast {batchKey}");
        tx.Commit();
    }

    public async Task AbandonAmbiguousBroadcastAsync(IDbConnection con, string batchKey,
        PayoutOutboxStatus expectedStatus, DateTime expectedUpdated, string proof, string requestHash, string actor,
        CancellationToken ct)
    {
        if(!IsCanonicalId(batchKey) || !IsCanonicalId(requestHash))
            throw new InvalidOperationException("Reconciliation identifiers must be canonical lowercase 64-hex values");
        if(expectedUpdated.Kind != DateTimeKind.Utc || string.IsNullOrWhiteSpace(proof) ||
            string.IsNullOrWhiteSpace(actor))
            throw new InvalidOperationException("Explicit risk proof, UTC snapshot, and actor are required");
        if(expectedStatus is not (PayoutOutboxStatus.Broadcasting or PayoutOutboxStatus.Unknown or
            PayoutOutboxStatus.Failed))
            throw new InvalidOperationException("Only broadcasting, unknown, or failed payouts may be abandoned");

        using var tx = con.BeginTransaction(IsolationLevel.Serializable);
        const string update = @"UPDATE payout_outbox
            SET status = 'abandoned', claimowner = NULL, claimexpires = NULL, updated = now()
            WHERE batchkey = @batchKey AND status = @expectedStatus
              AND updated = @expectedUpdated AND transactionid IS NULL
              AND candidatetransactionid IS NULL
              AND ((@expectedStatus IN ('broadcasting', 'unknown') AND claimowner IS NOT NULL AND claimexpires <= now())
                OR (@expectedStatus = 'failed' AND claimowner IS NULL AND claimexpires IS NULL))";
        if(await con.ExecuteAsync(new CommandDefinition(update,
            new { batchKey, expectedStatus = Status(expectedStatus), expectedUpdated }, tx,
            cancellationToken: ct)) != 1)
            throw new InvalidOperationException(
                $"Payout batch {batchKey} is not a candidate-free reconcilable {expectedStatus} payout");

        const string audit = @"INSERT INTO payout_outbox_reconciliation_audit
            (batchkey, action, previousstatus, previousupdated, transactionid, proof,
                requestsha256, actor, riskaccepted)
            VALUES (@batchKey, 'abandon-ambiguous-broadcast', @expectedStatus, @expectedUpdated,
                NULL, @proof, @requestHash, @actor, true)";
        if(await con.ExecuteAsync(new CommandDefinition(audit,
            new { batchKey, expectedStatus = Status(expectedStatus), expectedUpdated, proof, requestHash, actor }, tx,
            cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Failed to audit ambiguous payout abandonment {batchKey}");
        tx.Commit();
    }

    public async Task MarkUnknownAsync(IDbConnection con, string batchKey, PayoutBroadcastClaim claim,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        const string query = @"UPDATE payout_outbox
            SET status = 'unknown', updated = now()
            WHERE batchkey = @batchKey AND status = 'broadcasting'
                AND claimowner = @owner AND claimfencing = @fencing";
        if(await con.ExecuteAsync(new CommandDefinition(query,
            new { batchKey, claim.Owner, claim.Fencing }, cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox unknown transition for {batchKey}");
    }

    public async Task<PayoutOutboxRecord> GetOpenAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        const string query = @"SELECT batchkey, sourcekey, poolid, coin, outputs::text AS outputs,
                reservations::text AS reservations, paymentgeneration,
                networkid, daemonid, walletid, status, transactionid, candidatetransactionid,
                created, updated,
                claimowner, claimfencing, claimexpires
            FROM payout_outbox
            WHERE poolid = @poolId
                AND status IN ('prepared', 'broadcasting', 'broadcast', 'unknown', 'failed', 'identity_mismatch')";
        var row = await con.QuerySingleOrDefaultAsync<OutboxRow>(new CommandDefinition(query, new { poolId },
            cancellationToken: ct));
        if(row == null)
            return null;

        return CreateRecord(row);
    }

    public async Task<PayoutOutboxRecord> GetByBatchKeyAsync(IDbConnection con, string batchKey,
        CancellationToken ct)
    {
        const string query = @"SELECT batchkey, sourcekey, poolid, coin, outputs::text AS outputs,
                reservations::text AS reservations, paymentgeneration,
                networkid, daemonid, walletid, status, transactionid, candidatetransactionid,
                created, updated,
                claimowner, claimfencing, claimexpires
            FROM payout_outbox
            WHERE batchkey = @batchKey";
        var row = await con.QuerySingleOrDefaultAsync<OutboxRow>(new CommandDefinition(query, new { batchKey },
            cancellationToken: ct));
        if(row == null)
            return null;

        return CreateRecord(row);
    }

    public Task<DateTime?> GetLastCompletedAsync(IDbConnection con, string poolId, CancellationToken ct)
    {
        const string query = @"SELECT MAX(updated) FROM payout_outbox
            WHERE poolid = @poolId AND status = 'completed'";
        return con.ExecuteScalarAsync<DateTime?>(new CommandDefinition(query, new { poolId }, cancellationToken: ct));
    }

    public Task<string> GetTransactionIdAsync(IDbConnection con, string batchKey, CancellationToken ct)
    {
        const string query = @"SELECT transactionid FROM payout_outbox
            WHERE batchkey = @batchKey AND status IN ('broadcast', 'completed')";
        return con.ExecuteScalarAsync<string>(new CommandDefinition(query, new { batchKey }, cancellationToken: ct));
    }

    public async Task MarkCompletedAsync(IDbConnection con, IDbTransaction tx, string batchKey,
        string transactionId, CancellationToken ct)
    {
        const string query = @"UPDATE payout_outbox
            SET status = 'completed', updated = now()
            WHERE batchkey = @batchKey AND status = 'broadcast' AND transactionid = @transactionId";
        if(await con.ExecuteAsync(new CommandDefinition(query, new { batchKey, transactionId }, tx,
            cancellationToken: ct)) != 1)
            throw new InvalidOperationException($"Invalid payout outbox completion transition for {batchKey}");
    }

    private static PayoutOutboxRecord CreateRecord(OutboxRow row)
    {
        PayoutOutboxStatus status;
        if(string.Equals(row.Status, "identity_mismatch", StringComparison.Ordinal))
            status = PayoutOutboxStatus.IdentityMismatch;
        else if(!Enum.TryParse(row.Status, true, out status))
            throw new InvalidOperationException($"Unknown payout outbox status '{row.Status}'");

        return new PayoutOutboxRecord(row.BatchKey, row.SourceKey, row.PoolId, row.Coin,
            JsonConvert.DeserializeObject<PayoutOutboxOutput[]>(row.Outputs) ?? [], CreateIdentity(row), status,
            row.TransactionId, row.Created, row.Updated)
        {
            Reservations = string.IsNullOrWhiteSpace(row.Reservations)
                ? throw new InvalidOperationException($"Payout outbox {row.BatchKey} has no durable reservations")
                : JsonConvert.DeserializeObject<PayoutBalanceReservation[]>(row.Reservations) ?? [],
            PaymentGeneration = row.PaymentGeneration,
            CandidateTransactionId = row.CandidateTransactionId,
            ClaimOwner = row.ClaimOwner,
            ClaimFencing = row.ClaimFencing,
            ClaimExpires = row.ClaimExpires,
        };
    }

    private static PayoutSideEffectIdentity CreateIdentity(OutboxRow row)
    {
        if(string.IsNullOrWhiteSpace(row.NetworkId) || string.IsNullOrWhiteSpace(row.DaemonId) ||
            string.IsNullOrWhiteSpace(row.WalletId))
            return null;
        return PayoutSideEffectIdentity.Normalize(new(row.NetworkId, row.DaemonId, row.WalletId));
    }

    private static string Status(PayoutOutboxStatus status) => status switch
    {
        PayoutOutboxStatus.Broadcasting => "broadcasting",
        PayoutOutboxStatus.Unknown => "unknown",
        PayoutOutboxStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    private static bool IsCanonicalId(string value) => value?.Length == 64 &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void ValidateAmbiguousStatus(PayoutOutboxStatus status)
    {
        if(status is not PayoutOutboxStatus.Broadcasting and not PayoutOutboxStatus.Unknown and
            not PayoutOutboxStatus.Failed)
            throw new ArgumentOutOfRangeException(nameof(status), status,
                "Manual reconciliation is only valid for ambiguous payout states");
    }

    private static void ValidateHash(string value, string name)
    {
        if(value?.Length != 64 || value.Any(x => !Uri.IsHexDigit(x)) || value.Any(char.IsUpper))
            throw new ArgumentException("Expected a lowercase 64-character hexadecimal hash", name);
    }
}
