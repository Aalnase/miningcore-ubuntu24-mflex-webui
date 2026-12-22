BEGIN;

\if :{?miningcore_role}
\else
\set miningcore_role miningcore
\endif
SET ROLE :"miningcore_role";

CREATE TABLE IF NOT EXISTS auxpow_candidates
(
    id BIGSERIAL NOT NULL PRIMARY KEY,
    operationkey TEXT NOT NULL UNIQUE,
    poolid TEXT NOT NULL,
    parentnetworkid TEXT NOT NULL,
    parentdaemonid TEXT NOT NULL,
    auxiliarychain TEXT NOT NULL,
    auxiliarychainid INTEGER NOT NULL CHECK(auxiliarychainid > 0),
    auxiliarynetworkid TEXT NOT NULL,
    auxiliarydaemonid TEXT NOT NULL,
    blockhash TEXT NOT NULL,
    parentblockhash TEXT NOT NULL,
    auxpowpayload TEXT NOT NULL,
    auxpowpayloadhash TEXT NOT NULL,
    coinbasevalue BIGINT NOT NULL,
    rewardsnapshot JSONB NOT NULL,
    rewardsnapshotkey TEXT NOT NULL,
    status TEXT NOT NULL CONSTRAINT auxpow_candidates_status_check
        CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown')),
    claimowner TEXT NULL,
    claimexpires TIMESTAMPTZ NULL,
    claimgeneration BIGINT NOT NULL DEFAULT 0 CHECK(claimgeneration >= 0),
    created TIMESTAMPTZ NOT NULL,
    updated TIMESTAMPTZ NOT NULL
);

DROP INDEX IF EXISTS IDX_AUXPOW_CANDIDATES_POOL_CREATED;
CREATE INDEX IDX_AUXPOW_CANDIDATES_POOL_CREATED
    ON auxpow_candidates(poolid, created DESC);

ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS parentblockhash TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS parentnetworkid TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS parentdaemonid TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS auxiliarychain TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS auxiliarychainid INTEGER;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS auxiliarynetworkid TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS auxiliarydaemonid TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS auxpowpayload TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS auxpowpayloadhash TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS operationkey TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS rewardsnapshotkey TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS claimowner TEXT;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS claimexpires TIMESTAMPTZ;
ALTER TABLE auxpow_candidates ADD COLUMN IF NOT EXISTS claimgeneration BIGINT NOT NULL DEFAULT 0;

DO $$
BEGIN
    IF EXISTS (
        SELECT 1 FROM auxpow_candidates
        WHERE parentblockhash IS NULL OR auxpowpayload IS NULL OR auxpowpayloadhash IS NULL OR
            parentnetworkid IS NULL OR parentdaemonid IS NULL OR
            auxiliarynetworkid IS NULL OR auxiliarydaemonid IS NULL OR
            auxiliarychain IS NULL OR auxiliarychainid IS NULL OR rewardsnapshotkey IS NULL
    ) THEN
        RAISE EXCEPTION 'auxpow_candidates contains legacy rows without complete immutable identity; reconcile them before migration';
    END IF;
END $$;

ALTER TABLE auxpow_candidates ALTER COLUMN parentblockhash SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN parentnetworkid SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN parentdaemonid SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN auxiliarychain SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN auxiliarychainid SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN auxiliarynetworkid SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN auxiliarydaemonid SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN auxpowpayload SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN auxpowpayloadhash SET NOT NULL;
ALTER TABLE auxpow_candidates ALTER COLUMN rewardsnapshotkey SET NOT NULL;

ALTER TABLE auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_status_check;
ALTER TABLE auxpow_candidates ADD CONSTRAINT auxpow_candidates_status_check
    CHECK(status IN ('prepared', 'accepted', 'rejected', 'unknown')) NOT VALID;
ALTER TABLE auxpow_candidates VALIDATE CONSTRAINT auxpow_candidates_status_check;
ALTER TABLE auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_auxiliarychainid_check;
ALTER TABLE auxpow_candidates ADD CONSTRAINT auxpow_candidates_auxiliarychainid_check
    CHECK(auxiliarychainid > 0) NOT VALID;
ALTER TABLE auxpow_candidates VALIDATE CONSTRAINT auxpow_candidates_auxiliarychainid_check;
ALTER TABLE auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_claimgeneration_check;
ALTER TABLE auxpow_candidates ADD CONSTRAINT auxpow_candidates_claimgeneration_check
    CHECK(claimgeneration >= 0) NOT VALID;
ALTER TABLE auxpow_candidates VALIDATE CONSTRAINT auxpow_candidates_claimgeneration_check;

UPDATE auxpow_candidates
SET operationkey = octet_length(poolid)::text || ':' || poolid ||
    octet_length(parentnetworkid)::text || ':' || parentnetworkid ||
    octet_length(parentdaemonid)::text || ':' || parentdaemonid ||
    octet_length(auxiliarychain)::text || ':' || auxiliarychain ||
    octet_length(auxiliarychainid::text)::text || ':' || auxiliarychainid::text ||
    octet_length(auxiliarynetworkid)::text || ':' || auxiliarynetworkid ||
    octet_length(auxiliarydaemonid)::text || ':' || auxiliarydaemonid ||
    octet_length(blockhash)::text || ':' || blockhash ||
    octet_length(parentblockhash)::text || ':' || parentblockhash ||
    octet_length(auxpowpayloadhash)::text || ':' || auxpowpayloadhash ||
    octet_length(coinbasevalue::text)::text || ':' || coinbasevalue::text ||
    octet_length(rewardsnapshotkey)::text || ':' || rewardsnapshotkey
WHERE operationkey IS NULL;

ALTER TABLE auxpow_candidates ALTER COLUMN operationkey SET NOT NULL;
ALTER TABLE auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_blockhash_key;

DO $$
DECLARE
    constraint_name TEXT;
BEGIN
    FOR constraint_name IN
        SELECT c.conname
        FROM pg_constraint c
        WHERE c.conrelid = 'auxpow_candidates'::regclass
            AND c.contype = 'u'
            AND c.conkey = ARRAY[(
                SELECT a.attnum
                FROM pg_attribute a
                WHERE a.attrelid = c.conrelid AND a.attname = 'blockhash'
            )]::smallint[]
    LOOP
        EXECUTE format('ALTER TABLE auxpow_candidates DROP CONSTRAINT %I', constraint_name);
    END LOOP;
END $$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint c
        WHERE c.conrelid = 'auxpow_candidates'::regclass
            AND c.contype = 'u'
            AND c.conkey = ARRAY[(
                SELECT a.attnum
                FROM pg_attribute a
                WHERE a.attrelid = c.conrelid AND a.attname = 'operationkey'
            )]::smallint[]
    ) THEN
        ALTER TABLE auxpow_candidates
            ADD CONSTRAINT auxpow_candidates_operationkey_key UNIQUE (operationkey);
    END IF;
END $$;

DO $$
BEGIN
    ALTER TABLE auxpow_candidates DROP CONSTRAINT IF EXISTS auxpow_candidates_operationkey_consistent;
    ALTER TABLE auxpow_candidates
        ADD CONSTRAINT auxpow_candidates_operationkey_consistent CHECK(
            operationkey = octet_length(poolid)::text || ':' || poolid ||
                octet_length(parentnetworkid)::text || ':' || parentnetworkid ||
                octet_length(parentdaemonid)::text || ':' || parentdaemonid ||
                octet_length(auxiliarychain)::text || ':' || auxiliarychain ||
                octet_length(auxiliarychainid::text)::text || ':' || auxiliarychainid::text ||
                octet_length(auxiliarynetworkid)::text || ':' || auxiliarynetworkid ||
                octet_length(auxiliarydaemonid)::text || ':' || auxiliarydaemonid ||
                octet_length(blockhash)::text || ':' || blockhash ||
                octet_length(parentblockhash)::text || ':' || parentblockhash ||
                octet_length(auxpowpayloadhash)::text || ':' || auxpowpayloadhash ||
                octet_length(coinbasevalue::text)::text || ':' || coinbasevalue::text ||
                octet_length(rewardsnapshotkey)::text || ':' || rewardsnapshotkey) NOT VALID;
    ALTER TABLE auxpow_candidates
        DROP CONSTRAINT IF EXISTS auxpow_candidates_rewardsnapshotkey_consistent;
    ALTER TABLE auxpow_candidates
        ADD CONSTRAINT auxpow_candidates_rewardsnapshotkey_consistent CHECK(
            rewardsnapshotkey =
                octet_length(rewardsnapshot->>'Mode')::text || ':' || (rewardsnapshot->>'Mode') ||
                octet_length(COALESCE(rewardsnapshot->>'FbAddress', ''))::text || ':' ||
                    COALESCE(rewardsnapshot->>'FbAddress', '') ||
                octet_length(COALESCE(rewardsnapshot->>'ParentMflexAddress', ''))::text || ':' ||
                    COALESCE(rewardsnapshot->>'ParentMflexAddress', '')) NOT VALID;
    ALTER TABLE auxpow_candidates
        DROP CONSTRAINT IF EXISTS auxpow_candidates_claim_consistent;
    ALTER TABLE auxpow_candidates
        ADD CONSTRAINT auxpow_candidates_claim_consistent CHECK(
            (claimowner IS NULL AND claimexpires IS NULL) OR
            (claimowner IS NOT NULL AND claimexpires IS NOT NULL AND status IN ('prepared', 'unknown'))) NOT VALID;
END $$;

ALTER TABLE auxpow_candidates VALIDATE CONSTRAINT auxpow_candidates_operationkey_consistent;
ALTER TABLE auxpow_candidates VALIDATE CONSTRAINT auxpow_candidates_rewardsnapshotkey_consistent;
ALTER TABLE auxpow_candidates VALIDATE CONSTRAINT auxpow_candidates_claim_consistent;

DROP INDEX IF EXISTS IDX_AUXPOW_CANDIDATES_RECOVERY;
CREATE INDEX IDX_AUXPOW_CANDIDATES_RECOVERY
    ON auxpow_candidates(poolid, status, claimexpires, updated)
    WHERE status IN ('prepared', 'unknown');
DROP INDEX IF EXISTS UQ_AUXPOW_CANDIDATES_POOL_ACTIVE_BLOCK;
CREATE UNIQUE INDEX UQ_AUXPOW_CANDIDATES_POOL_ACTIVE_BLOCK
    ON auxpow_candidates(poolid, blockhash)
    WHERE status IN ('prepared', 'unknown', 'accepted');

CREATE TABLE IF NOT EXISTS payout_worker_cycles
(
    singleton SMALLINT NOT NULL PRIMARY KEY CHECK(singleton = 1),
    cycleid BIGINT NOT NULL CHECK(cycleid >= 0),
    started TIMESTAMPTZ NULL,
    completed TIMESTAMPTZ NULL,
    observedpoolids TEXT[] NULL,
    CHECK(completed IS NULL OR (started IS NOT NULL AND completed >= started)),
    CONSTRAINT payout_worker_cycles_observed_complete
        CHECK(completed IS NULL OR observedpoolids IS NOT NULL),
    CONSTRAINT payout_worker_cycles_observed_nonnull
        CHECK(observedpoolids IS NULL OR array_position(observedpoolids, NULL) IS NULL)
);
ALTER TABLE payout_worker_cycles
    ADD COLUMN IF NOT EXISTS observedpoolids TEXT[] NULL;
UPDATE payout_worker_cycles
SET observedpoolids = ARRAY[]::TEXT[]
WHERE completed IS NOT NULL AND observedpoolids IS NULL;
DO $$
BEGIN
    ALTER TABLE payout_worker_cycles
        DROP CONSTRAINT IF EXISTS payout_worker_cycles_observed_complete;
    ALTER TABLE payout_worker_cycles
        ADD CONSTRAINT payout_worker_cycles_observed_complete
        CHECK(completed IS NULL OR observedpoolids IS NOT NULL) NOT VALID;
    ALTER TABLE payout_worker_cycles
        DROP CONSTRAINT IF EXISTS payout_worker_cycles_observed_nonnull;
    ALTER TABLE payout_worker_cycles
        ADD CONSTRAINT payout_worker_cycles_observed_nonnull
        CHECK(observedpoolids IS NULL OR array_position(observedpoolids, NULL) IS NULL) NOT VALID;
END $$;
ALTER TABLE payout_worker_cycles VALIDATE CONSTRAINT payout_worker_cycles_observed_complete;
ALTER TABLE payout_worker_cycles VALIDATE CONSTRAINT payout_worker_cycles_observed_nonnull;
INSERT INTO payout_worker_cycles(singleton, cycleid)
VALUES (1, 0)
ON CONFLICT (singleton) DO NOTHING;

CREATE TABLE IF NOT EXISTS payout_outbox
(
    id BIGSERIAL NOT NULL PRIMARY KEY,
    batchkey TEXT NOT NULL UNIQUE,
    sourcekey TEXT NOT NULL,
    poolid TEXT NOT NULL,
    coin TEXT NOT NULL,
    outputs JSONB NOT NULL,
    status TEXT NOT NULL CHECK(status IN ('prepared', 'broadcasting', 'broadcast', 'completed', 'unknown', 'failed')),
    transactionid TEXT NULL,
    created TIMESTAMPTZ NOT NULL,
    updated TIMESTAMPTZ NOT NULL,
    CHECK((status IN ('broadcast', 'completed')) = (transactionid IS NOT NULL))
);

DROP INDEX IF EXISTS IDX_PAYOUT_OUTBOX_POOL_CREATED;
CREATE INDEX IDX_PAYOUT_OUTBOX_POOL_CREATED
    ON payout_outbox(poolid, created DESC);
DROP INDEX IF EXISTS IDX_PAYOUT_OUTBOX_STATUS_UPDATED;
CREATE INDEX IDX_PAYOUT_OUTBOX_STATUS_UPDATED
    ON payout_outbox(status, updated);
DROP INDEX IF EXISTS UQ_PAYOUT_OUTBOX_POOL_OPEN;
CREATE UNIQUE INDEX UQ_PAYOUT_OUTBOX_POOL_OPEN ON payout_outbox(poolid)
    WHERE status IN ('prepared', 'broadcasting', 'broadcast', 'unknown', 'failed');

COMMIT;
