BEGIN;

\if :{?miningcore_role}
\else
\set miningcore_role miningcore
\endif
SET ROLE :"miningcore_role";
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS networkid TEXT;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS daemonid TEXT;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS walletid TEXT;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS reservations JSONB;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS paymentgeneration TEXT;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS claimowner TEXT;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS claimfencing BIGINT NOT NULL DEFAULT 0;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS claimexpires TIMESTAMPTZ;
ALTER TABLE payout_outbox ADD COLUMN IF NOT EXISTS candidatetransactionid TEXT;

DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM payout_outbox
        WHERE networkid IS NULL OR daemonid IS NULL OR walletid IS NULL
            OR reservations IS NULL OR paymentgeneration IS NULL
    ) THEN
        RAISE EXCEPTION 'payout_outbox contains legacy rows without identity/reservations/payment generation; reconcile them before migration';
    END IF;
END $$;

ALTER TABLE payout_outbox ALTER COLUMN networkid SET NOT NULL;
ALTER TABLE payout_outbox ALTER COLUMN daemonid SET NOT NULL;
ALTER TABLE payout_outbox ALTER COLUMN walletid SET NOT NULL;
ALTER TABLE payout_outbox ALTER COLUMN reservations SET NOT NULL;
ALTER TABLE payout_outbox ALTER COLUMN paymentgeneration SET NOT NULL;

ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_status_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_status_check
    CHECK(status IN ('prepared', 'broadcasting', 'broadcast', 'completed', 'unknown', 'failed', 'identity_mismatch', 'abandoned')) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_status_check;

ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_networkid_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_networkid_check
    CHECK(networkid ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_networkid_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_daemonid_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_daemonid_check
    CHECK(daemonid ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_daemonid_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_walletid_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_walletid_check
    CHECK(walletid ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_walletid_check;

ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_paymentgeneration_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_paymentgeneration_check
    CHECK(paymentgeneration ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_paymentgeneration_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_claimowner_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_claimowner_check
    CHECK(claimowner IS NULL OR claimowner ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_claimowner_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_claimfencing_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_claimfencing_check
    CHECK(claimfencing >= 0) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_claimfencing_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_claim_pair_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_claim_pair_check
    CHECK((claimowner IS NULL) = (claimexpires IS NULL)) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_claim_pair_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_broadcasting_claim_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_broadcasting_claim_check
    CHECK(status <> 'broadcasting' OR (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND claimfencing > 0)) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_broadcasting_claim_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_reservations_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_reservations_check
    CHECK(jsonb_typeof(reservations) = 'array' AND jsonb_array_length(reservations) > 0) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_reservations_check;

ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_transactionid_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_transactionid_check
    CHECK(transactionid IS NULL OR transactionid ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_transactionid_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_candidate_transactionid_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_candidate_transactionid_check
    CHECK(candidatetransactionid IS NULL OR candidatetransactionid ~ '^[0-9a-f]{64}$') NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_candidate_transactionid_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_candidate_state_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_candidate_state_check
    CHECK(candidatetransactionid IS NULL OR status IN ('broadcasting', 'unknown')) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_candidate_state_check;
ALTER TABLE payout_outbox DROP CONSTRAINT IF EXISTS payout_outbox_transaction_state_check;
ALTER TABLE payout_outbox ADD CONSTRAINT payout_outbox_transaction_state_check
    CHECK((status IN ('broadcast', 'completed')) = (transactionid IS NOT NULL)) NOT VALID;
ALTER TABLE payout_outbox VALIDATE CONSTRAINT payout_outbox_transaction_state_check;

DROP INDEX IF EXISTS UQ_PAYOUT_OUTBOX_POOL_OPEN;
CREATE UNIQUE INDEX UQ_PAYOUT_OUTBOX_POOL_OPEN ON payout_outbox(poolid)
    WHERE status IN ('prepared', 'broadcasting', 'broadcast', 'unknown', 'failed', 'identity_mismatch');

COMMIT;
