BEGIN;

\if :{?miningcore_role}
\else
\set miningcore_role miningcore
\endif
SET ROLE :"miningcore_role";

CREATE TABLE IF NOT EXISTS payout_outbox_reconciliation_audit
(
    id BIGSERIAL NOT NULL PRIMARY KEY,
    batchkey TEXT NOT NULL,
    action TEXT NOT NULL,
    previousstatus TEXT NOT NULL,
    previousupdated TIMESTAMPTZ NOT NULL,
    transactionid TEXT NULL,
    proof TEXT NOT NULL,
    requestsha256 TEXT NOT NULL,
    actor TEXT NOT NULL,
    created TIMESTAMPTZ NOT NULL DEFAULT now()
);

ALTER TABLE payout_outbox_reconciliation_audit
    ADD COLUMN IF NOT EXISTS riskaccepted BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE payout_outbox_reconciliation_audit
    ALTER COLUMN riskaccepted DROP DEFAULT;

DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT conname FROM pg_constraint
        WHERE conrelid = 'payout_outbox_reconciliation_audit'::regclass
          AND contype = 'c'
    LOOP
        EXECUTE format('ALTER TABLE payout_outbox_reconciliation_audit DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;
END $$;
DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT conname FROM pg_constraint
        WHERE conrelid = 'payout_outbox_reconciliation_audit'::regclass
          AND contype = 'f'
    LOOP
        EXECUTE format('ALTER TABLE payout_outbox_reconciliation_audit DROP CONSTRAINT %I',
            constraint_name);
    END LOOP;
END $$;
ALTER TABLE payout_outbox_reconciliation_audit
    ADD CONSTRAINT payout_outbox_reconciliation_audit_batchkey_fkey
        FOREIGN KEY(batchkey) REFERENCES payout_outbox(batchkey) NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_action_check
        CHECK(action IN ('attach-verified-broadcast', 'abandon-ambiguous-broadcast')) NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_previousstatus_check
        CHECK(previousstatus IN ('broadcasting', 'unknown', 'failed')) NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_transactionid_check
        CHECK(transactionid ~ '^[0-9a-f]{64}$') NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_proof_check
        CHECK(char_length(btrim(proof)) > 0) NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_requestsha256_check
        CHECK(requestsha256 ~ '^[0-9a-f]{64}$') NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_actor_check
        CHECK(char_length(btrim(actor)) > 0) NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_action_transaction_check
        CHECK((action = 'attach-verified-broadcast') = (transactionid IS NOT NULL)) NOT VALID,
    ADD CONSTRAINT payout_outbox_reconciliation_risk_check
        CHECK(riskaccepted = (action = 'abandon-ambiguous-broadcast')) NOT VALID;
ALTER TABLE payout_outbox_reconciliation_audit
    VALIDATE CONSTRAINT payout_outbox_reconciliation_audit_batchkey_fkey,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_action_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_previousstatus_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_transactionid_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_proof_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_requestsha256_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_actor_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_action_transaction_check,
    VALIDATE CONSTRAINT payout_outbox_reconciliation_risk_check;

DROP INDEX IF EXISTS IDX_PAYOUT_OUTBOX_RECONCILIATION_AUDIT_BATCHKEY;
CREATE INDEX IDX_PAYOUT_OUTBOX_RECONCILIATION_AUDIT_BATCHKEY
    ON payout_outbox_reconciliation_audit(batchkey, created DESC);

COMMIT;
