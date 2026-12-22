using System.Data;
using Dapper;
using Miningcore.Blockchain.Bitcoin;
using Miningcore.Persistence.Model;
using Miningcore.Persistence.Repositories;
using Newtonsoft.Json;
using Npgsql;

namespace Miningcore.Persistence.Postgres.Repositories;

public class AuxPowCandidateRepository : IAuxPowCandidateRepository
{
    private sealed class RecoverableRow
    {
        public string PoolId { get; set; }
        public string ParentNetworkId { get; set; }
        public string ParentDaemonId { get; set; }
        public string AuxiliaryChain { get; set; }
        public int AuxiliaryChainId { get; set; }
        public string AuxiliaryNetworkId { get; set; }
        public string AuxiliaryDaemonId { get; set; }
        public string BlockHash { get; set; }
        public string ParentBlockHash { get; set; }
        public string AuxPowPayload { get; set; }
        public string AuxPowPayloadHash { get; set; }
        public long CoinbaseValue { get; set; }
        public string RewardSnapshot { get; set; }
        public long ClaimGeneration { get; set; }
        public DateTime Created { get; set; }
        public DateTime Updated { get; set; }
    }

    public async Task<bool> IsReadyAsync(IDbConnection con, CancellationToken ct)
    {
        const string schemaQuery = @"SELECT
            to_regclass('public.auxpow_candidates') IS NOT NULL
            AND to_regclass('public.payout_worker_cycles') IS NOT NULL
            AND to_regclass('public.payout_outbox') IS NOT NULL
            AND to_regclass('public.payout_outbox_reconciliation_audit') IS NOT NULL
            AND (
                SELECT count(*) = 21
                FROM information_schema.columns
                WHERE table_schema = 'public'
                    AND table_name = 'auxpow_candidates'
                    AND (column_name, data_type, is_nullable) IN (
                        ('operationkey', 'text', 'NO'),
                        ('poolid', 'text', 'NO'),
                        ('parentnetworkid', 'text', 'NO'),
                        ('parentdaemonid', 'text', 'NO'),
                        ('auxiliarychain', 'text', 'NO'),
                        ('auxiliarychainid', 'integer', 'NO'),
                        ('auxiliarynetworkid', 'text', 'NO'),
                        ('auxiliarydaemonid', 'text', 'NO'),
                        ('blockhash', 'text', 'NO'),
                        ('parentblockhash', 'text', 'NO'),
                        ('auxpowpayload', 'text', 'NO'),
                        ('auxpowpayloadhash', 'text', 'NO'),
                        ('coinbasevalue', 'bigint', 'NO'),
                        ('rewardsnapshot', 'jsonb', 'NO'),
                        ('rewardsnapshotkey', 'text', 'NO'),
                        ('status', 'text', 'NO'),
                        ('claimowner', 'text', 'YES'),
                        ('claimexpires', 'timestamp with time zone', 'YES'),
                        ('claimgeneration', 'bigint', 'NO'),
                        ('created', 'timestamp with time zone', 'NO'),
                        ('updated', 'timestamp with time zone', 'NO')))
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'public.auxpow_candidates'::regclass
                    AND contype = 'u'
                    AND pg_get_constraintdef(oid) = 'UNIQUE (operationkey)')
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'public.auxpow_candidates'::regclass
                    AND contype = 'c'
                    AND conname = 'auxpow_candidates_status_check'
                    AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'public.auxpow_candidates'::regclass
                    AND contype = 'c'
                    AND conname = 'auxpow_candidates_auxiliarychainid_check'
                    AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'public.auxpow_candidates'::regclass
                    AND contype = 'c'
                    AND conname = 'auxpow_candidates_operationkey_consistent'
                    AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'public.auxpow_candidates'::regclass
                    AND contype = 'c'
                    AND conname = 'auxpow_candidates_rewardsnapshotkey_consistent'
                    AND convalidated)
            AND EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'public.auxpow_candidates'::regclass
                    AND contype = 'c'
                    AND conname = 'auxpow_candidates_claim_consistent'
                    AND convalidated)
            AND NOT EXISTS (
                SELECT 1 FROM pg_constraint c
                WHERE c.conrelid = 'public.auxpow_candidates'::regclass
                    AND c.contype = 'u'
                    AND c.conkey = ARRAY[(
                        SELECT a.attnum FROM pg_attribute a
                        WHERE a.attrelid = c.conrelid AND a.attname = 'blockhash'
                    )]::smallint[])
            AND EXISTS (
                SELECT 1 FROM pg_indexes
                WHERE schemaname = 'public' AND tablename = 'auxpow_candidates'
                    AND indexname = 'idx_auxpow_candidates_recovery')
            AND EXISTS (
                SELECT 1 FROM pg_indexes
                WHERE schemaname = 'public' AND tablename = 'auxpow_candidates'
                    AND indexname = 'uq_auxpow_candidates_pool_active_block'
                    AND indexdef LIKE 'CREATE UNIQUE INDEX%'
                    AND indexdef LIKE '%(poolid, blockhash)%'
                    AND indexdef LIKE '%prepared%'
                    AND indexdef LIKE '%unknown%'
                    AND indexdef LIKE '%accepted%')
            AND (
                SELECT count(*) = 18
                FROM information_schema.columns
                WHERE table_schema = 'public'
                    AND table_name = 'payout_outbox'
                    AND (column_name, data_type, is_nullable) IN (
                        ('batchkey', 'text', 'NO'),
                        ('sourcekey', 'text', 'NO'),
                        ('poolid', 'text', 'NO'),
                        ('coin', 'text', 'NO'),
                        ('outputs', 'jsonb', 'NO'),
                        ('reservations', 'jsonb', 'NO'),
                        ('paymentgeneration', 'text', 'NO'),
                        ('networkid', 'text', 'NO'),
                        ('daemonid', 'text', 'NO'),
                        ('walletid', 'text', 'NO'),
                        ('status', 'text', 'NO'),
                        ('transactionid', 'text', 'YES'),
                        ('candidatetransactionid', 'text', 'YES'),
                        ('claimowner', 'text', 'YES'),
                        ('claimfencing', 'bigint', 'NO'),
                        ('claimexpires', 'timestamp with time zone', 'YES'),
                        ('created', 'timestamp with time zone', 'NO'),
                        ('updated', 'timestamp with time zone', 'NO')))
            AND (
                SELECT count(*) = 14
                FROM pg_constraint
                WHERE conrelid = 'public.payout_outbox'::regclass
                    AND contype = 'c'
                    AND convalidated
                    AND conname IN (
                        'payout_outbox_status_check',
                        'payout_outbox_networkid_check',
                        'payout_outbox_daemonid_check',
                        'payout_outbox_walletid_check',
                        'payout_outbox_paymentgeneration_check',
                        'payout_outbox_claimowner_check',
                        'payout_outbox_claimfencing_check',
                        'payout_outbox_claim_pair_check',
                        'payout_outbox_broadcasting_claim_check',
                        'payout_outbox_reservations_check',
                        'payout_outbox_transactionid_check',
                        'payout_outbox_candidate_transactionid_check',
                        'payout_outbox_candidate_state_check',
                        'payout_outbox_transaction_state_check'))
            AND (
                SELECT count(*) = 10
                FROM information_schema.columns
                WHERE table_schema = 'public'
                    AND table_name = 'payout_outbox_reconciliation_audit'
                    AND (column_name, data_type, is_nullable) IN (
                        ('batchkey', 'text', 'NO'),
                        ('action', 'text', 'NO'),
                        ('previousstatus', 'text', 'NO'),
                        ('previousupdated', 'timestamp with time zone', 'NO'),
                        ('transactionid', 'text', 'YES'),
                        ('proof', 'text', 'NO'),
                        ('requestsha256', 'text', 'NO'),
                        ('actor', 'text', 'NO'),
                        ('riskaccepted', 'boolean', 'NO'),
                        ('created', 'timestamp with time zone', 'NO')))
            AND EXISTS (
                SELECT 1 FROM pg_constraint c
                WHERE c.conrelid = 'public.payout_outbox_reconciliation_audit'::regclass
                    AND c.confrelid = 'public.payout_outbox'::regclass
                    AND c.contype = 'f'
                    AND c.conkey = ARRAY[(
                        SELECT a.attnum FROM pg_attribute a
                        WHERE a.attrelid = c.conrelid AND a.attname = 'batchkey'
                    )]::smallint[]
                    AND c.confkey = ARRAY[(
                        SELECT a.attnum FROM pg_attribute a
                        WHERE a.attrelid = c.confrelid AND a.attname = 'batchkey'
                    )]::smallint[])
            AND (
                SELECT count(*) = 8
                FROM pg_constraint
                WHERE conrelid = 'public.payout_outbox_reconciliation_audit'::regclass
                    AND contype = 'c'
                    AND convalidated
                    AND conname IN (
                        'payout_outbox_reconciliation_action_check',
                        'payout_outbox_reconciliation_previousstatus_check',
                        'payout_outbox_reconciliation_transactionid_check',
                        'payout_outbox_reconciliation_proof_check',
                        'payout_outbox_reconciliation_requestsha256_check',
                        'payout_outbox_reconciliation_actor_check',
                        'payout_outbox_reconciliation_action_transaction_check',
                        'payout_outbox_reconciliation_risk_check'))
            AND EXISTS (
                SELECT 1 FROM pg_indexes
                WHERE schemaname = 'public' AND tablename = 'payout_outbox'
                    AND indexname = 'uq_payout_outbox_pool_open' AND indexdef LIKE 'CREATE UNIQUE INDEX%')";

        try
        {
            if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(schemaQuery, cancellationToken: ct)))
                return false;

            using var tx = con.BeginTransaction();
            try
            {
                const string createAuxPowConstraintReference = @"CREATE TEMP TABLE auxpow_candidates_constraint_reference
                    (LIKE public.auxpow_candidates INCLUDING DEFAULTS) ON COMMIT DROP;
                    ALTER TABLE auxpow_candidates_constraint_reference ADD CONSTRAINT auxpow_candidates_status_check
                        CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown'));
                    ALTER TABLE auxpow_candidates_constraint_reference ADD CONSTRAINT auxpow_candidates_claim_consistent
                        CHECK((claimowner IS NULL AND claimexpires IS NULL) OR
                            (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND
                                status IN ('prepared', 'unknown')));";
                await con.ExecuteAsync(new CommandDefinition(createAuxPowConstraintReference,
                    transaction: tx, cancellationToken: ct));

                const string exactAuxPowConstraintQuery = @"WITH expected(name) AS (VALUES
                        ('auxpow_candidates_status_check'),
                        ('auxpow_candidates_claim_consistent'))
                    SELECT count(*) = 2
                    FROM expected
                    JOIN pg_constraint actual
                        ON actual.conrelid = 'public.auxpow_candidates'::regclass
                        AND actual.contype = 'c'
                        AND actual.convalidated
                        AND actual.conname = expected.name
                    JOIN pg_constraint reference
                        ON reference.conrelid = 'pg_temp.auxpow_candidates_constraint_reference'::regclass
                        AND reference.contype = 'c'
                        AND reference.convalidated
                        AND reference.conname = expected.name
                    JOIN information_schema.table_constraints actual_metadata
                        ON actual_metadata.constraint_schema = 'public'
                        AND actual_metadata.table_name = 'auxpow_candidates'
                        AND actual_metadata.constraint_name = expected.name
                        AND actual_metadata.constraint_type = 'CHECK'
                        AND actual_metadata.enforced = 'YES'
                    WHERE pg_get_expr(actual.conbin, actual.conrelid, true) =
                        pg_get_expr(reference.conbin, reference.conrelid, true)";
                if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(exactAuxPowConstraintQuery,
                    transaction: tx, cancellationToken: ct)))
                    return false;

                const string createPayoutConstraintReference = @"CREATE TEMP TABLE payout_outbox_constraint_reference
                    (LIKE public.payout_outbox INCLUDING DEFAULTS) ON COMMIT DROP;
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_status_check
                        CHECK(status IN ('prepared', 'broadcasting', 'broadcast', 'completed', 'unknown', 'failed', 'identity_mismatch', 'abandoned'));
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_networkid_check
                        CHECK(networkid ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_daemonid_check
                        CHECK(daemonid ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_walletid_check
                        CHECK(walletid ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_paymentgeneration_check
                        CHECK(paymentgeneration ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_claimowner_check
                        CHECK(claimowner IS NULL OR claimowner ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_claimfencing_check
                        CHECK(claimfencing >= 0);
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_claim_pair_check
                        CHECK((claimowner IS NULL) = (claimexpires IS NULL));
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_broadcasting_claim_check
                        CHECK(status <> 'broadcasting' OR
                            (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND claimfencing > 0));
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_reservations_check
                        CHECK(jsonb_typeof(reservations) = 'array' AND jsonb_array_length(reservations) > 0);
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_transactionid_check
                        CHECK(transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_candidate_transactionid_check
                        CHECK(candidatetransactionid IS NULL OR candidatetransactionid ~ '^[0-9a-f]{64}$');
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_candidate_state_check
                        CHECK(candidatetransactionid IS NULL OR status IN ('broadcasting', 'unknown'));
                    ALTER TABLE payout_outbox_constraint_reference ADD CONSTRAINT payout_outbox_transaction_state_check
                        CHECK((status IN ('broadcast', 'completed')) = (transactionid IS NOT NULL));";
                await con.ExecuteAsync(new CommandDefinition(createPayoutConstraintReference,
                    transaction: tx, cancellationToken: ct));

                const string exactPayoutConstraintQuery = @"WITH expected(name) AS (VALUES
                        ('payout_outbox_status_check'),
                        ('payout_outbox_networkid_check'),
                        ('payout_outbox_daemonid_check'),
                        ('payout_outbox_walletid_check'),
                        ('payout_outbox_paymentgeneration_check'),
                        ('payout_outbox_claimowner_check'),
                        ('payout_outbox_claimfencing_check'),
                        ('payout_outbox_claim_pair_check'),
                        ('payout_outbox_broadcasting_claim_check'),
                        ('payout_outbox_reservations_check'),
                        ('payout_outbox_transactionid_check'),
                        ('payout_outbox_candidate_transactionid_check'),
                        ('payout_outbox_candidate_state_check'),
                        ('payout_outbox_transaction_state_check'))
                    SELECT count(*) = 14
                    FROM expected
                    JOIN pg_constraint actual
                        ON actual.conrelid = 'public.payout_outbox'::regclass
                        AND actual.contype = 'c'
                        AND actual.convalidated
                        AND actual.conname = expected.name
                    JOIN pg_constraint reference
                        ON reference.conrelid = 'pg_temp.payout_outbox_constraint_reference'::regclass
                        AND reference.contype = 'c'
                        AND reference.convalidated
                        AND reference.conname = expected.name
                    JOIN information_schema.table_constraints actual_metadata
                        ON actual_metadata.constraint_schema = 'public'
                        AND actual_metadata.table_name = 'payout_outbox'
                        AND actual_metadata.constraint_name = expected.name
                        AND actual_metadata.constraint_type = 'CHECK'
                        AND actual_metadata.enforced = 'YES'
                    WHERE pg_get_expr(actual.conbin, actual.conrelid, true) =
                        pg_get_expr(reference.conbin, reference.conrelid, true)";
                if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(exactPayoutConstraintQuery,
                    transaction: tx, cancellationToken: ct)))
                    return false;

                const string createAuditConstraintReference = @"CREATE TEMP TABLE payout_outbox_reconciliation_constraint_reference
                    (LIKE public.payout_outbox_reconciliation_audit INCLUDING DEFAULTS) ON COMMIT DROP;
                    ALTER TABLE payout_outbox_reconciliation_constraint_reference
                        ADD CONSTRAINT payout_outbox_reconciliation_action_check
                            CHECK(action IN ('attach-verified-broadcast', 'abandon-ambiguous-broadcast')),
                        ADD CONSTRAINT payout_outbox_reconciliation_previousstatus_check
                            CHECK(previousstatus IN ('broadcasting', 'unknown', 'failed')),
                        ADD CONSTRAINT payout_outbox_reconciliation_transactionid_check
                            CHECK(transactionid ~ '^[0-9a-f]{64}$'),
                        ADD CONSTRAINT payout_outbox_reconciliation_proof_check
                            CHECK(char_length(btrim(proof)) > 0),
                        ADD CONSTRAINT payout_outbox_reconciliation_requestsha256_check
                            CHECK(requestsha256 ~ '^[0-9a-f]{64}$'),
                        ADD CONSTRAINT payout_outbox_reconciliation_actor_check
                            CHECK(char_length(btrim(actor)) > 0),
                        ADD CONSTRAINT payout_outbox_reconciliation_action_transaction_check
                            CHECK((action = 'attach-verified-broadcast') = (transactionid IS NOT NULL)),
                        ADD CONSTRAINT payout_outbox_reconciliation_risk_check
                            CHECK(riskaccepted = (action = 'abandon-ambiguous-broadcast'));";
                await con.ExecuteAsync(new CommandDefinition(createAuditConstraintReference,
                    transaction: tx, cancellationToken: ct));

                const string exactAuditConstraintQuery = @"WITH expected(name) AS (VALUES
                        ('payout_outbox_reconciliation_action_check'),
                        ('payout_outbox_reconciliation_previousstatus_check'),
                        ('payout_outbox_reconciliation_transactionid_check'),
                        ('payout_outbox_reconciliation_proof_check'),
                        ('payout_outbox_reconciliation_requestsha256_check'),
                        ('payout_outbox_reconciliation_actor_check'),
                        ('payout_outbox_reconciliation_action_transaction_check'),
                        ('payout_outbox_reconciliation_risk_check'))
                    SELECT count(*) = 8
                    FROM expected
                    JOIN pg_constraint actual
                        ON actual.conrelid = 'public.payout_outbox_reconciliation_audit'::regclass
                        AND actual.contype = 'c'
                        AND actual.convalidated
                        AND actual.conname = expected.name
                    JOIN pg_constraint reference
                        ON reference.conrelid =
                            'pg_temp.payout_outbox_reconciliation_constraint_reference'::regclass
                        AND reference.contype = 'c'
                        AND reference.convalidated
                        AND reference.conname = expected.name
                    JOIN information_schema.table_constraints actual_metadata
                        ON actual_metadata.constraint_schema = 'public'
                        AND actual_metadata.table_name = 'payout_outbox_reconciliation_audit'
                        AND actual_metadata.constraint_name = expected.name
                        AND actual_metadata.constraint_type = 'CHECK'
                        AND actual_metadata.enforced = 'YES'
                    WHERE pg_get_expr(actual.conbin, actual.conrelid, true) =
                        pg_get_expr(reference.conbin, reference.conrelid, true)";
                if(!await con.ExecuteScalarAsync<bool>(new CommandDefinition(exactAuditConstraintQuery,
                    transaction: tx, cancellationToken: ct)))
                    return false;

                const string writeProbe = @"INSERT INTO auxpow_candidates
                    (operationkey, poolid, parentnetworkid, parentdaemonid,
                        auxiliarychain, auxiliarychainid, auxiliarynetworkid, auxiliarydaemonid,
                        blockhash, parentblockhash,
                        auxpowpayload, auxpowpayloadhash, coinbasevalue, rewardsnapshot, rewardsnapshotkey,
                        status, created, updated)
                    VALUES (@operationKey, '__readiness__', @parentNetworkId, @parentDaemonId,
                        '__chain__', 1, @auxiliaryNetworkId, @auxiliaryDaemonId,
                        @blockHash, @parentBlockHash,
                        '__payload__', @payloadHash, 0, CAST(@rewardSnapshot AS jsonb), @rewardSnapshotKey,
                        'prepared', now(), now())";
                var probe = new AuxPowCandidate
                {
                    PoolId = "__readiness__",
                    ParentNetworkId = new string('c', 64),
                    ParentDaemonId = new string('d', 64),
                    AuxiliaryChain = "__chain__",
                    AuxiliaryChainId = 1,
                    AuxiliaryNetworkId = new string('a', 64),
                    AuxiliaryDaemonId = "__daemon__",
                    BlockHash = $"__readiness__{Guid.NewGuid():N}",
                    ParentBlockHash = "__parent__",
                    AuxPowPayloadHash = "__payload_hash__",
                    RewardSnapshot = new RewardSnapshot(MergeMiningPayoutMode.UnroutedAuxPow, null, null),
                };
                await con.ExecuteAsync(new CommandDefinition(writeProbe, new
                {
                    probe.OperationKey,
                    probe.ParentNetworkId,
                    probe.ParentDaemonId,
                    probe.AuxiliaryNetworkId,
                    probe.AuxiliaryDaemonId,
                    probe.BlockHash,
                    probe.ParentBlockHash,
                    payloadHash = probe.AuxPowPayloadHash,
                    rewardSnapshot = JsonConvert.SerializeObject(probe.RewardSnapshot),
                    probe.RewardSnapshotKey,
                }, tx, cancellationToken: ct));

                var replacementProbe = new AuxPowCandidate
                {
                    PoolId = probe.PoolId,
                    ParentNetworkId = probe.ParentNetworkId,
                    ParentDaemonId = probe.ParentDaemonId,
                    AuxiliaryChain = probe.AuxiliaryChain,
                    AuxiliaryChainId = probe.AuxiliaryChainId,
                    AuxiliaryNetworkId = probe.AuxiliaryNetworkId,
                    AuxiliaryDaemonId = probe.AuxiliaryDaemonId,
                    BlockHash = probe.BlockHash,
                    ParentBlockHash = "__replacement_parent__",
                    AuxPowPayloadHash = "__replacement_payload_hash__",
                    RewardSnapshot = probe.RewardSnapshot,
                };
                await con.ExecuteAsync(new CommandDefinition("SAVEPOINT active_replacement_probe",
                    transaction: tx, cancellationToken: ct));
                try
                {
                    await con.ExecuteAsync(new CommandDefinition(writeProbe, new
                    {
                        replacementProbe.OperationKey,
                        replacementProbe.ParentNetworkId,
                        replacementProbe.ParentDaemonId,
                        replacementProbe.AuxiliaryNetworkId,
                        replacementProbe.AuxiliaryDaemonId,
                        replacementProbe.BlockHash,
                        parentBlockHash = replacementProbe.ParentBlockHash,
                        payloadHash = replacementProbe.AuxPowPayloadHash,
                        rewardSnapshot = JsonConvert.SerializeObject(replacementProbe.RewardSnapshot),
                        replacementProbe.RewardSnapshotKey,
                    }, tx, cancellationToken: ct));
                    throw new InvalidOperationException("Active AuxPoW child-block uniqueness is missing");
                }
                catch(PostgresException ex) when(ex.SqlState == PostgresErrorCodes.UniqueViolation)
                {
                    await con.ExecuteAsync(new CommandDefinition("ROLLBACK TO SAVEPOINT active_replacement_probe",
                        transaction: tx, cancellationToken: ct));
                }
                await con.ExecuteAsync(new CommandDefinition("RELEASE SAVEPOINT active_replacement_probe",
                    transaction: tx, cancellationToken: ct));
                await con.ExecuteAsync(new CommandDefinition(@"UPDATE auxpow_candidates
                    SET status = 'rejected', updated = now()
                    WHERE operationkey = @operationKey", new { probe.OperationKey }, tx,
                    cancellationToken: ct));
                await con.ExecuteAsync(new CommandDefinition(writeProbe, new
                {
                    replacementProbe.OperationKey,
                    replacementProbe.ParentNetworkId,
                    replacementProbe.ParentDaemonId,
                    replacementProbe.AuxiliaryNetworkId,
                    replacementProbe.AuxiliaryDaemonId,
                    replacementProbe.BlockHash,
                    parentBlockHash = replacementProbe.ParentBlockHash,
                    payloadHash = replacementProbe.AuxPowPayloadHash,
                    rewardSnapshot = JsonConvert.SerializeObject(replacementProbe.RewardSnapshot),
                    replacementProbe.RewardSnapshotKey,
                }, tx, cancellationToken: ct));

                const string auxSemanticsProbe = @"DO $probe$
                    DECLARE
                        invalid_block TEXT := '__invalid__' || txid_current()::text;
                        claim_block TEXT := '__claim__' || txid_current()::text;
                        status_block TEXT := '__status__' || txid_current()::text;
                        reward_key TEXT := '1:50:0:';
                        parent_network_id TEXT := repeat('c', 64);
                        parent_daemon_id TEXT := repeat('d', 64);
                        network_id TEXT := repeat('a', 64);
                        daemon_id TEXT := '__daemon__';
                        claim_operation TEXT :=
                            octet_length('__readiness__')::text || ':' || '__readiness__' ||
                            octet_length(parent_network_id)::text || ':' || parent_network_id ||
                            octet_length(parent_daemon_id)::text || ':' || parent_daemon_id ||
                            octet_length('__chain__')::text || ':' || '__chain__' || '1:1' ||
                            octet_length(network_id)::text || ':' || network_id ||
                            octet_length(daemon_id)::text || ':' || daemon_id ||
                            octet_length(claim_block)::text || ':' || claim_block ||
                            octet_length('__claim_parent__')::text || ':' || '__claim_parent__' ||
                            octet_length('__claim_payload_hash__')::text || ':' || '__claim_payload_hash__' ||
                            '1:0' || octet_length(reward_key)::text || ':' || reward_key;
                        status_operation TEXT :=
                            octet_length('__readiness__')::text || ':' || '__readiness__' ||
                            octet_length(parent_network_id)::text || ':' || parent_network_id ||
                            octet_length(parent_daemon_id)::text || ':' || parent_daemon_id ||
                            octet_length('__chain__')::text || ':' || '__chain__' || '1:1' ||
                            octet_length(network_id)::text || ':' || network_id ||
                            octet_length(daemon_id)::text || ':' || daemon_id ||
                            octet_length(status_block)::text || ':' || status_block ||
                            octet_length('__status_parent__')::text || ':' || '__status_parent__' ||
                            octet_length('__status_payload_hash__')::text || ':' || '__status_payload_hash__' ||
                            '1:0' || octet_length(reward_key)::text || ':' || reward_key;
                    BEGIN
                        BEGIN
                            INSERT INTO auxpow_candidates
                                (operationkey, poolid, parentnetworkid, parentdaemonid,
                                    auxiliarychain, auxiliarychainid, auxiliarynetworkid, auxiliarydaemonid, blockhash,
                                    parentblockhash, auxpowpayload, auxpowpayloadhash, coinbasevalue,
                                    rewardsnapshot, rewardsnapshotkey, status, created, updated)
                            VALUES ('invalid-operation-key', '__readiness__', parent_network_id, parent_daemon_id,
                                '__chain__', 1, network_id, daemon_id, invalid_block,
                                '__parent__', '__payload__', '__payload_hash__', 0,
                                '{""Mode"":5,""FbAddress"":null,""ParentMflexAddress"":null}'::jsonb, reward_key,
                                'prepared', now(), now());
                            RAISE EXCEPTION 'operationkey consistency check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO auxpow_candidates
                                (operationkey, poolid, parentnetworkid, parentdaemonid,
                                    auxiliarychain, auxiliarychainid, auxiliarynetworkid, auxiliarydaemonid, blockhash,
                                    parentblockhash, auxpowpayload, auxpowpayloadhash, coinbasevalue,
                                    rewardsnapshot, rewardsnapshotkey, status, created, updated)
                            VALUES ('invalid-chain-id', '__readiness__', parent_network_id, parent_daemon_id,
                                '__chain__', 0, network_id, daemon_id,
                                invalid_block || '-chain-id', '__parent__', '__payload__', '__payload_hash__', 0,
                                '{""Mode"":5,""FbAddress"":null,""ParentMflexAddress"":null}'::jsonb, reward_key,
                                'prepared', now(), now());
                            RAISE EXCEPTION 'positive auxiliary chain-id check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO auxpow_candidates
                                (operationkey, poolid, parentnetworkid, parentdaemonid,
                                    auxiliarychain, auxiliarychainid, auxiliarynetworkid, auxiliarydaemonid, blockhash,
                                    parentblockhash, auxpowpayload, auxpowpayloadhash, coinbasevalue,
                                    rewardsnapshot, rewardsnapshotkey, status,
                                    claimowner, created, updated)
                            VALUES (claim_operation, '__readiness__', parent_network_id, parent_daemon_id,
                                '__chain__', 1, network_id, daemon_id, claim_block,
                                '__claim_parent__', '__payload__', '__claim_payload_hash__',
                                0, '{""Mode"":5,""FbAddress"":null,""ParentMflexAddress"":null}'::jsonb,
                                reward_key, 'prepared', '__claim_owner__', now(), now());
                            RAISE EXCEPTION 'claim consistency check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO auxpow_candidates
                                (operationkey, poolid, parentnetworkid, parentdaemonid,
                                    auxiliarychain, auxiliarychainid, auxiliarynetworkid, auxiliarydaemonid, blockhash,
                                    parentblockhash, auxpowpayload, auxpowpayloadhash, coinbasevalue,
                                    rewardsnapshot, rewardsnapshotkey, status, created, updated)
                            VALUES (status_operation, '__readiness__', parent_network_id, parent_daemon_id,
                                '__chain__', 1, network_id, daemon_id, status_block,
                                '__status_parent__', '__payload__', '__status_payload_hash__',
                                0, '{""Mode"":5,""FbAddress"":null,""ParentMflexAddress"":null}'::jsonb,
                                reward_key, 'invalid', now(), now());
                            RAISE EXCEPTION 'AuxPoW status check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                    END
                    $probe$;";
                await con.ExecuteAsync(new CommandDefinition(auxSemanticsProbe,
                    transaction: tx, cancellationToken: ct));

                const string payoutSemanticsProbe = @"DO $probe$
                    DECLARE
                        open_status TEXT;
                        readiness_key TEXT := '__readiness__' || txid_current()::text;
                        network_id TEXT := repeat('a', 64);
                        daemon_id TEXT := repeat('b', 64);
                        wallet_id TEXT := repeat('c', 64);
                        payment_generation TEXT := repeat('e', 64);
                        claim_owner TEXT := repeat('f', 64);
                        transaction_id TEXT := repeat('d', 64);
                        outputs_json JSONB := '[{""Address"":""address"",""Amount"":1}]'::jsonb;
                        reservations_json JSONB := '[{""Address"":""address"",""Amount"":1,""Updated"":""2026-07-31T20:00:00Z""}]'::jsonb;
                    BEGIN
                        INSERT INTO payout_outbox
                            (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                networkid, daemonid, walletid, status, created, updated)
                        VALUES (readiness_key, readiness_key, readiness_key, 'READINESS',
                            outputs_json, reservations_json, payment_generation,
                            network_id, daemon_id, wallet_id, 'prepared', now(), now());

                        FOREACH open_status IN ARRAY ARRAY['prepared', 'broadcasting', 'broadcast',
                            'unknown', 'failed', 'identity_mismatch']
                        LOOP
                            BEGIN
                                INSERT INTO payout_outbox
                                    (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                        networkid, daemonid, walletid, status, transactionid,
                                        claimowner, claimfencing, claimexpires, created, updated)
                                VALUES (readiness_key || '-' || open_status, readiness_key,
                                    readiness_key, 'READINESS', outputs_json, reservations_json,
                                    payment_generation, network_id, daemon_id, wallet_id, open_status,
                                    CASE WHEN open_status = 'broadcast' THEN transaction_id ELSE NULL END,
                                    CASE WHEN open_status = 'broadcasting' THEN claim_owner ELSE NULL END,
                                    CASE WHEN open_status = 'broadcasting' THEN 1 ELSE 0 END,
                                    CASE WHEN open_status = 'broadcasting' THEN now() + interval '5 minutes' ELSE NULL END,
                                    now(), now());
                                RAISE EXCEPTION 'open payout uniqueness is missing for status %', open_status;
                            EXCEPTION WHEN unique_violation THEN NULL;
                            END;
                        END LOOP;

                        INSERT INTO payout_outbox
                            (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                networkid, daemonid, walletid, status, transactionid, created, updated)
                        VALUES (readiness_key || '-completed', readiness_key, readiness_key, 'READINESS',
                            outputs_json, reservations_json, payment_generation,
                            network_id, daemon_id, wallet_id, 'completed', transaction_id, now(), now());

                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-broadcast', readiness_key,
                                readiness_key || '-invalid', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, daemon_id, wallet_id, 'broadcast', now(), now());
                            RAISE EXCEPTION 'broadcast transaction-id check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-status', readiness_key,
                                readiness_key || '-invalid-status', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, daemon_id, wallet_id, 'invalid', now(), now());
                            RAISE EXCEPTION 'payout status check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-network', readiness_key,
                                readiness_key || '-invalid-network', 'READINESS', outputs_json, reservations_json,
                                payment_generation, repeat('A', 64), daemon_id, wallet_id, 'prepared', now(), now());
                            RAISE EXCEPTION 'network identity check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-daemon', readiness_key,
                                readiness_key || '-invalid-daemon', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, repeat('B', 64), wallet_id, 'prepared', now(), now());
                            RAISE EXCEPTION 'daemon identity check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-wallet', readiness_key,
                                readiness_key || '-invalid-wallet', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, daemon_id, repeat('C', 64), 'prepared', now(), now());
                            RAISE EXCEPTION 'wallet identity check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-generation', readiness_key,
                                readiness_key || '-invalid-generation', 'READINESS', outputs_json, reservations_json,
                                repeat('E', 64), network_id, daemon_id, wallet_id, 'prepared', now(), now());
                            RAISE EXCEPTION 'payment-generation check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status,
                                    claimowner, claimexpires, created, updated)
                            VALUES (readiness_key || '-invalid-claim-owner', readiness_key,
                                readiness_key || '-invalid-claim-owner', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, daemon_id, wallet_id, 'prepared',
                                'invalid', now() + interval '5 minutes', now(), now());
                            RAISE EXCEPTION 'claim-owner identity check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, claimfencing, created, updated)
                            VALUES (readiness_key || '-invalid-fencing', readiness_key,
                                readiness_key || '-invalid-fencing', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, daemon_id, wallet_id, 'prepared', -1, now(), now());
                            RAISE EXCEPTION 'non-negative claim-fencing check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, claimowner, created, updated)
                            VALUES (readiness_key || '-invalid-claim-pair', readiness_key,
                                readiness_key || '-invalid-claim-pair', 'READINESS', outputs_json, reservations_json,
                                payment_generation, network_id, daemon_id, wallet_id, 'prepared',
                                claim_owner, now(), now());
                            RAISE EXCEPTION 'claim owner/expiry pair check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-broadcasting-claim', readiness_key,
                                readiness_key || '-invalid-broadcasting-claim', 'READINESS', outputs_json,
                                reservations_json, payment_generation, network_id, daemon_id, wallet_id,
                                'broadcasting', now(), now());
                            RAISE EXCEPTION 'broadcasting claim check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-reservations-type', readiness_key,
                                readiness_key || '-invalid-reservations-type', 'READINESS', outputs_json,
                                '{}'::jsonb, payment_generation, network_id, daemon_id, wallet_id,
                                'prepared', now(), now());
                            RAISE EXCEPTION 'reservation array-type check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-invalid-reservations-empty', readiness_key,
                                readiness_key || '-invalid-reservations-empty', 'READINESS', outputs_json,
                                '[]'::jsonb, payment_generation, network_id, daemon_id, wallet_id,
                                'prepared', now(), now());
                            RAISE EXCEPTION 'non-empty reservation check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, transactionid, created, updated)
                            VALUES (readiness_key || '-invalid-transaction', readiness_key,
                                readiness_key || '-invalid-transaction', 'READINESS', outputs_json,
                                reservations_json, payment_generation, network_id, daemon_id, wallet_id,
                                'completed', repeat('D', 64), now(), now());
                            RAISE EXCEPTION 'transaction-id format check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, created, updated)
                            VALUES (readiness_key || '-completed-without-transaction', readiness_key,
                                readiness_key || '-completed-without-transaction', 'READINESS', outputs_json,
                                reservations_json, payment_generation, network_id, daemon_id, wallet_id,
                                'completed', now(), now());
                            RAISE EXCEPTION 'completed transaction-id check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                        BEGIN
                            INSERT INTO payout_outbox
                                (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                    networkid, daemonid, walletid, status, transactionid, created, updated)
                            VALUES (readiness_key || '-prepared-with-transaction', readiness_key,
                                readiness_key || '-prepared-with-transaction', 'READINESS', outputs_json,
                                reservations_json, payment_generation, network_id, daemon_id, wallet_id,
                                'prepared', transaction_id, now(), now());
                            RAISE EXCEPTION 'non-final transaction-id check is missing';
                        EXCEPTION WHEN check_violation THEN NULL;
                        END;
                    END
                    $probe$;";
                await con.ExecuteAsync(new CommandDefinition(payoutSemanticsProbe,
                    transaction: tx, cancellationToken: ct));

                const string auditSemanticsProbe = @"DO $probe$
                    DECLARE
                        audit_key TEXT := '__audit__' || txid_current()::text;
                        network_id TEXT := repeat('a', 64);
                        daemon_id TEXT := repeat('b', 64);
                        wallet_id TEXT := repeat('c', 64);
                        payment_generation TEXT := repeat('e', 64);
                        transaction_id TEXT := repeat('d', 64);
                    BEGIN
                        INSERT INTO payout_outbox
                            (batchkey, sourcekey, poolid, coin, outputs, reservations, paymentgeneration,
                                networkid, daemonid, walletid, status, transactionid, created, updated)
                        VALUES (audit_key, audit_key, audit_key, 'READINESS',
                            '[{""Address"":""address"",""Amount"":1}]'::jsonb,
                            '[{""Address"":""address"",""Amount"":1,""Updated"":""2026-07-31T20:00:00Z""}]'::jsonb,
                            payment_generation, network_id, daemon_id, wallet_id,
                            'completed', transaction_id, now(), now());
                        INSERT INTO payout_outbox_reconciliation_audit
                            (batchkey, action, previousstatus, previousupdated, transactionid,
                                proof, requestsha256, actor, riskaccepted, created)
                        VALUES (audit_key, 'attach-verified-broadcast', 'unknown', now(),
                            transaction_id, '__proof__', repeat('a', 64), '__actor__', false, now());

                        BEGIN
                            INSERT INTO payout_outbox_reconciliation_audit
                                (batchkey, action, previousstatus, previousupdated, transactionid,
                                    proof, requestsha256, actor, riskaccepted, created)
                            VALUES (audit_key || '-missing', 'attach-verified-broadcast', 'unknown', now(),
                                transaction_id, '__proof__', repeat('b', 64), '__actor__', false, now());
                            RAISE EXCEPTION 'reconciliation audit foreign key is missing';
                        EXCEPTION WHEN foreign_key_violation THEN NULL;
                        END;
                    END
                    $probe$;";
                await con.ExecuteAsync(new CommandDefinition(auditSemanticsProbe,
                    transaction: tx, cancellationToken: ct));
                return true;
            }
            finally
            {
                tx.Rollback();
            }
        }
        catch
        {
            return false;
        }
    }

    public async Task<AuxPowCandidatePrepareResult> PrepareAsync(IDbConnection con, AuxPowCandidate candidate,
        CancellationToken ct)
    {
        const string query = @"WITH inserted AS (
            INSERT INTO auxpow_candidates
            (operationkey, poolid, parentnetworkid, parentdaemonid,
                auxiliarychain, auxiliarychainid, auxiliarynetworkid, auxiliarydaemonid,
                blockhash, parentblockhash,
                auxpowpayload, auxpowpayloadhash, coinbasevalue, rewardsnapshot, rewardsnapshotkey,
                status, created, updated)
            VALUES (@operationKey, @poolId, @parentNetworkId, @parentDaemonId,
                @auxiliaryChain, @auxiliaryChainId, @auxiliaryNetworkId, @auxiliaryDaemonId,
                @blockHash, @parentBlockHash,
                @auxPowPayload, @auxPowPayloadHash, @coinbaseValue, CAST(@rewardSnapshot AS jsonb),
                @rewardSnapshotKey, 'prepared', now(), now())
            ON CONFLICT DO NOTHING
            RETURNING 'inserted' AS result
        )
        SELECT result FROM inserted
        UNION ALL
        SELECT 'existing_' || status
        FROM auxpow_candidates
        WHERE operationkey = @operationKey
            AND poolid = @poolId
            AND parentnetworkid = @parentNetworkId
            AND parentdaemonid = @parentDaemonId
            AND auxiliarychain = @auxiliaryChain
            AND auxiliarychainid = @auxiliaryChainId
            AND auxiliarynetworkid = @auxiliaryNetworkId
            AND auxiliarydaemonid = @auxiliaryDaemonId
            AND blockhash = @blockHash
            AND parentblockhash = @parentBlockHash
            AND auxpowpayload = @auxPowPayload
            AND auxpowpayloadhash = @auxPowPayloadHash
            AND coinbasevalue = @coinbaseValue
            AND rewardsnapshot = CAST(@rewardSnapshot AS jsonb)
            AND rewardsnapshotkey = @rewardSnapshotKey
        LIMIT 1";

        var result = await con.ExecuteScalarAsync<string>(new CommandDefinition(query, new
        {
            candidate.OperationKey,
            candidate.PoolId,
            candidate.ParentNetworkId,
            candidate.ParentDaemonId,
            candidate.AuxiliaryChain,
            candidate.AuxiliaryChainId,
            candidate.AuxiliaryNetworkId,
            candidate.AuxiliaryDaemonId,
            candidate.BlockHash,
            candidate.ParentBlockHash,
            candidate.AuxPowPayload,
            candidate.AuxPowPayloadHash,
            candidate.CoinbaseValue,
            rewardSnapshot = JsonConvert.SerializeObject(candidate.RewardSnapshot),
            candidate.RewardSnapshotKey,
        }, cancellationToken: ct));

        return result switch
        {
            "inserted" => AuxPowCandidatePrepareResult.Inserted,
            "existing_prepared" => AuxPowCandidatePrepareResult.ExistingPrepared,
            "existing_accepted" => AuxPowCandidatePrepareResult.ExistingAccepted,
            "existing_rejected" => AuxPowCandidatePrepareResult.ExistingRejected,
            "existing_unknown" => AuxPowCandidatePrepareResult.ExistingUnknown,
            null => AuxPowCandidatePrepareResult.Conflict,
            _ => throw new InvalidOperationException($"Unexpected AuxPoW prepare result '{result}'"),
        };
    }

    public async Task<long?> ClaimPreparedAsync(IDbConnection con, string operationKey, string claimOwner,
        TimeSpan claimLease, CancellationToken ct)
    {
        if(claimLease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(claimLease));

        const string query = @"UPDATE auxpow_candidates
            SET claimowner = @claimOwner, claimexpires = now() + @claimLease,
                claimgeneration = claimgeneration + 1, updated = now()
            WHERE operationkey = @operationKey
                AND status = 'prepared'
                AND claimowner IS NULL
            RETURNING claimgeneration";
        return await con.ExecuteScalarAsync<long?>(new CommandDefinition(query,
            new { operationKey, claimOwner, claimLease }, cancellationToken: ct));
    }

    public async Task<bool> RenewClaimAsync(IDbConnection con, string operationKey, string claimOwner,
        long claimGeneration, TimeSpan claimLease, CancellationToken ct)
    {
        if(claimLease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(claimLease));

        const string query = @"UPDATE auxpow_candidates
            SET claimexpires = now() + @claimLease, updated = now()
            WHERE operationkey = @operationKey
                AND claimowner = @claimOwner
                AND claimgeneration = @claimGeneration
                AND claimexpires > now()
                AND status IN ('prepared', 'unknown')";
        return await con.ExecuteAsync(new CommandDefinition(query,
            new { operationKey, claimOwner, claimGeneration, claimLease }, cancellationToken: ct)) == 1;
    }

    public async Task<AuxPowCandidate[]> ClaimRecoverableAsync(IDbConnection con, string poolId,
        string parentNetworkId, string parentDaemonId, string auxiliaryChain, int auxiliaryChainId,
        string auxiliaryNetworkId, string auxiliaryDaemonId,
        string claimOwner, TimeSpan staleGrace, TimeSpan claimLease, CancellationToken ct)
    {
        if(staleGrace < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(staleGrace));
        if(claimLease <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(claimLease));

        const string query = @"WITH claimable AS (
                SELECT id
                FROM auxpow_candidates
                WHERE poolid = @poolId
                    AND parentnetworkid = @parentNetworkId
                    AND parentdaemonid = @parentDaemonId
                    AND auxiliarychain = @auxiliaryChain
                    AND auxiliarychainid = @auxiliaryChainId
                    AND auxiliarynetworkid = @auxiliaryNetworkId
                    AND auxiliarydaemonid = @auxiliaryDaemonId
                    AND status IN ('prepared', 'unknown')
                    AND ((claimowner IS NULL AND updated <= now() - @staleGrace)
                        OR claimexpires <= now())
                ORDER BY created
                FOR UPDATE SKIP LOCKED
                LIMIT 1
            )
            UPDATE auxpow_candidates AS candidate
            SET claimowner = @claimOwner, claimexpires = now() + @claimLease,
                claimgeneration = candidate.claimgeneration + 1, updated = now()
            FROM claimable
            WHERE candidate.id = claimable.id
            RETURNING candidate.poolid, candidate.parentnetworkid, candidate.parentdaemonid,
                candidate.auxiliarychain, candidate.auxiliarychainid,
                candidate.auxiliarynetworkid, candidate.auxiliarydaemonid,
                candidate.blockhash, candidate.parentblockhash,
                candidate.auxpowpayload, candidate.auxpowpayloadhash, candidate.coinbasevalue,
                candidate.rewardsnapshot::text AS rewardsnapshot, candidate.claimgeneration,
                candidate.created, candidate.updated";
        var rows = await con.QueryAsync<RecoverableRow>(new CommandDefinition(query,
            new
            {
                poolId, parentNetworkId, parentDaemonId, auxiliaryChain, auxiliaryChainId,
                auxiliaryNetworkId, auxiliaryDaemonId, claimOwner,
                staleGrace, claimLease,
            },
            cancellationToken: ct));
        return rows.Select(row => new AuxPowCandidate
        {
            PoolId = row.PoolId,
            ParentNetworkId = row.ParentNetworkId,
            ParentDaemonId = row.ParentDaemonId,
            AuxiliaryChain = row.AuxiliaryChain,
            AuxiliaryChainId = row.AuxiliaryChainId,
            AuxiliaryNetworkId = row.AuxiliaryNetworkId,
            AuxiliaryDaemonId = row.AuxiliaryDaemonId,
            BlockHash = row.BlockHash,
            ParentBlockHash = row.ParentBlockHash,
            AuxPowPayload = row.AuxPowPayload,
            AuxPowPayloadHash = row.AuxPowPayloadHash,
            CoinbaseValue = row.CoinbaseValue,
            RewardSnapshot = JsonConvert.DeserializeObject<RewardSnapshot>(row.RewardSnapshot),
            ClaimGeneration = row.ClaimGeneration,
            Created = row.Created,
        }).ToArray();
    }

    public async Task<bool> SetStatusAsync(IDbConnection con, string operationKey, AuxPowCandidateStatus status,
        CancellationToken ct)
    {
        const string query = @"UPDATE auxpow_candidates
            SET status = @status, claimowner = NULL, claimexpires = NULL, updated = now()
            WHERE operationkey = @operationKey
                AND claimowner IS NULL
                AND (status IN ('prepared', 'unknown') OR status = @status)";

        var affected = await con.ExecuteAsync(new CommandDefinition(query, new
        {
            operationKey,
            status = status.ToString().ToLowerInvariant(),
        }, cancellationToken: ct));
        return affected == 1;
    }

    public async Task<bool> SetClaimedStatusAsync(IDbConnection con, string operationKey, string claimOwner,
        long claimGeneration, AuxPowCandidateStatus status, CancellationToken ct)
    {
        const string query = @"UPDATE auxpow_candidates
            SET status = @status, claimowner = NULL, claimexpires = NULL, updated = now()
            WHERE operationkey = @operationKey
                AND claimowner = @claimOwner
                AND claimgeneration = @claimGeneration
                AND claimexpires > now()
                AND status IN ('prepared', 'unknown')";

        var affected = await con.ExecuteAsync(new CommandDefinition(query, new
        {
            operationKey,
            claimOwner,
            claimGeneration,
            status = status.ToString().ToLowerInvariant(),
        }, cancellationToken: ct));
        return affected == 1;
    }
}
